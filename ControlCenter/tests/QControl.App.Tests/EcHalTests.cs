using System.IO;
using System.Reflection;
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

    private static Device Nl5Device(bool writesAllowed)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "ControlCenter", "devices", "quanta-nl5.json");
        var raw = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        Assert.NotNull(raw);
        raw!["writes_allowed"] = writesAllowed;
        return new Device(raw);
    }

    private static Device WritableDisabledDevice() => Nl5Device(false);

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

    [Fact]
    public void EnvInfo_按当前设备实例失效_总闸切换后与写许可一致()
    {
        var off = Nl5Device(false);
        var on = Nl5Device(true);
        var fake = new FakeTransport(off.Ec);
        Device current = off;
        using var hal = new EcHal(fake, () => current);

        var before = hal.EnvInfo();
        Assert.False(before["write_ok"]!.GetValue<bool>());

        current = on;
        var enabled = hal.EnvInfo();
        Assert.Equal(enabled["admin"]!.GetValue<bool>(), enabled["write_ok"]!.GetValue<bool>());

        current = off;
        var after = hal.EnvInfo();
        Assert.False(after["write_ok"]!.GetValue<bool>());
        Assert.Equal(before["hint"]?.GetValue<string>(), after["hint"]?.GetValue<string>());

        // 白盒核对缓存键确实跟着 Device 实例走，避免非管理员环境下行为断言无法区分
        var key = typeof(EcHal).GetField("_envDevice", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(key);
        Assert.Same(off, key!.GetValue(hal));
    }

    [Fact]
    public void SetBacklightZones_只写亮度但分区表缺地址时返回失败而不是抛异常()
    {
        var device = Nl5Device(true);
        var fake = new FakeTransport(device.Ec);
        using var hal = new EcHal(fake, () => device);

        var res = hal.SetBacklightZones(2, [(5, [1, 2, 3])], brightnessOnly: true);
        Assert.False(res["ok"]!.GetValue<bool>());
        Assert.Contains("0x0104", res["error"]!.GetValue<string>());
        Assert.Equal(0, fake.Exchanges);
    }
}
