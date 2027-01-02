using System.IO;
using System.Text.Json.Nodes;
using QControl.App.Power;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Hal.Ec;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App.Tests;

/// <summary>
/// 风扇外部安全守护的离线回归：ACPI 13/15 分级、操作轨迹窗口、
/// 写入闸门拦目标但放行交回、系统睡眠通知的生命周期。全程假传输，不碰真实 EC。
/// </summary>
public class FanSafetyTests
{
    private sealed class FakeTransport(EcSpec spec) : IEcTransport
    {
        public int Exchanges;
        public EcSpec Spec { get; } = spec;
        public string? ChannelReason => null;
        public double DefaultGap { get; set; } = 0.45;
        public double ReadGap { get; set; } = 0.05;
        public double BurstGap { get; set; }
        public EcBreaker Breaker { get; } = new();
        public string? LastError => null;
        public EcStats Stats => new(0, 0);
        public EcLinkState BreakerState() => Breaker.State(0);
        public (bool Ok, string? Detail) Available() => (true, null);
        public byte[] Exchange(byte[] request, ushort group, ushort sub, bool verifyEcho,
            double? gap = null, int? attempts = null, bool isWrite = false, bool escape = false)
        {
            Exchanges++;
            return request;
        }
        public IDisposable WriteBurst(double gap) => new Noop();
        public byte[] PeekBuffer() => new byte[GmWmi.BufferSize];
        public void Dispose() { }

        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private static Device Nl5()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "ControlCenter", "devices", "quanta-nl5.json");
        var raw = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        Assert.NotNull(raw);
        raw!["writes_allowed"] = true;
        return new Device(raw);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(9, true)]
    public void 只有ACPI13达到阈值才熔断(int timeouts, bool expectFuse)
        => Assert.Equal(expectFuse, AcpiEventPolicy.ShouldFuse(timeouts));

    [Fact]
    public void ACPI13与15分属超时与噪声_阈值只认13()
    {
        Assert.Equal(13, AcpiEventPolicy.TimeoutId);
        Assert.Equal(15, AcpiEventPolicy.OtherId);
        Assert.Equal(10, AcpiEventPolicy.WindowMinutes);
        Assert.False(AcpiEventPolicy.ShouldFuse(0));
    }

    [Fact]
    public void 操作轨迹只取事件前后窗口且最多八条()
    {
        var center = DateTime.UtcNow;
        for (var i = 0; i < 12; i++)
            EcOpTrace.Record($"0x020{i % 5:X} 读", "ok", 12.3);

        var around = EcOpTrace.Around(center, 5, 8);
        Assert.Equal(8, around.Count);
        Assert.All(around, op => Assert.Contains("ok", op.Text()));
        Assert.Empty(EcOpTrace.Around(center.AddHours(-1), 5, 8));
    }

    [Fact]
    public void 写入闸门拦住所有目标写入但放行交回固件()
    {
        var dev = Nl5();
        var fake = new FakeTransport(dev.Ec);
        using var hal = new EcHal(fake, () => dev)
        {
            FanWriteGate = () => "唤醒等待交还确认",
        };

        var setEx = Assert.Throws<WriteDeniedException>(() => hal.SetFans(50, 50));
        Assert.Contains("唤醒等待交还确认", setEx.Message);
        var maxEx = Assert.Throws<WriteDeniedException>(() => hal.SetOemFanMax());
        Assert.Contains("唤醒等待交还确认", maxEx.Message);
        Assert.Equal(0, fake.Exchanges);

        // 交回是恢复动作，永不被闸门挡住（否则"停写"会变成"把转速钉死"）。
        // 测试进程可能不是管理员：这时交回会被权限门禁挡下，但绝不能是唤醒闸门挡的。
        try { _ = hal.ReleaseToEc(); }
        catch (WriteDeniedException e)
        {
            Assert.DoesNotContain("唤醒等待交还确认", e.Message);
        }
    }

    [Fact]
    public void 睡眠守护未注册时也可安全释放()
    {
        using var guard = new SuspendGuard(_ => { });
        guard.Start();   // 成败取决于系统权限，但成功与失败两条路径都不能抛
        guard.Dispose();
    }
}
