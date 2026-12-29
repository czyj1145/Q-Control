using System.IO;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Hal.Ec;
using QControl.Hal.Wmi;

namespace QControl.App.Tests;

/// <summary>
/// EcHal 通过 IEcTransport 注入假传输：验证写门禁在碰硬件之前就拒绝，
/// 不依赖管理员权限或真实 EC。
/// </summary>
public class EcHalTests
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

    private static Device WritableDisabledDevice()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "ControlCenter", "devices", "quanta-nl5.json");
        var raw = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        Assert.NotNull(raw);
        raw!["writes_allowed"] = false;
        return new Device(raw);
    }

    [Fact]
    public void 未开放写入的机型在碰传输层之前拒绝写命令()
    {
        var device = WritableDisabledDevice();
        var fake = new FakeTransport(device.Ec);
        using var hal = new EcHal(fake, () => device);

        var ex = Assert.Throws<WriteDeniedException>(() => hal.SetPerfMode(2));
        Assert.Contains("EC 写入", ex.Message);
        Assert.Equal(0, fake.Exchanges);
    }

    [Fact]
    public void 传输层接口可替换且门禁读取同一份设备状态()
    {
        var device = WritableDisabledDevice();
        var fake = new FakeTransport(device.Ec);
        using var hal = new EcHal(fake, () => device);

        Assert.Same(fake, hal.Transport);
        Assert.Same(device.Ec, hal.Spec);
        Assert.Equal(0, fake.Exchanges);
    }
}
