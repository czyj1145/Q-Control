using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 固件指纹与"保护性只读"。
///
/// 起因：机型档案里的 EC 偏移是按某个 BIOS 版本标定的。BIOS 一升级，偏移可能整体位移；
/// 继续按旧档案写就是拿硬件试错。这里的用例钉三件事：
///   ① 首次运行只建基线、不报警；
///   ② 版本变了必须判漂移，并且能把"从哪个版本到哪个版本"说出来；
///   ③ 重新采集（Remember）之后自动恢复，不需要用户再点一个"我确认"。
/// </summary>
public sealed class FirmwareMemoTests
{
    private const string Key = "colorful|colorful g16 pro|nl5";

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "qcontrol-fw-" + Guid.NewGuid().ToString("N") + ".json");

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        try { if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp"); } catch { }
    }

    [Fact]
    public void 第一次见到这台机器只建基线不报警()
    {
        var p = TempPath();
        try
        {
            var m = new FirmwareMemo(p);
            var v = m.Check(Key, "NL5V10");

            Assert.False(v.Drift);
            Assert.Null(v.Known);              // 之前没记过
            Assert.Equal("NL5V10", v.Current);
            Assert.Equal("NL5V10", new FirmwareMemo(p).Known(Key));   // 真落盘了
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 版本一致不报_版本变了报并且带两个版本()
    {
        var p = TempPath();
        try
        {
            var m = new FirmwareMemo(p);
            m.Check(Key, "NL5V10");

            Assert.False(m.Check(Key, "NL5V10").Drift);

            var v = m.Check(Key, "NL5V11");
            Assert.True(v.Drift);
            Assert.Equal("NL5V10", v.Known);
            Assert.Equal("NL5V11", v.Current);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 重新采集后基线跟着走_漂移解除()
    {
        var p = TempPath();
        try
        {
            var m = new FirmwareMemo(p);
            m.Check(Key, "NL5V10");
            Assert.True(m.Check(Key, "NL5V11").Drift);

            Assert.True(m.Remember(Key, "NL5V11"));
            Assert.False(m.Check(Key, "NL5V11").Drift);
            Assert.False(m.Remember(Key, "NL5V11"));      // 已经一样，不重复写盘
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 没有BIOS版本时不判漂移()
    {
        var p = TempPath();
        try
        {
            var m = new FirmwareMemo(p);
            Assert.False(m.Check(Key, null).Drift);
            Assert.False(m.Check(Key, "  ").Drift);
            Assert.False(m.Check(null, "NL5V10").Drift);  // 没有机器身份就不记
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 备忘文件坏了当作没记过()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, "不是 JSON");
            var m = new FirmwareMemo(p);
            Assert.False(m.Check(Key, "NL5V10").Drift);
            Assert.Equal("NL5V10", m.Known(Key));
        }
        finally { Cleanup(p); }
    }
}

/// <summary>
/// 保护性只读（<see cref="Device.WithReadOnly"/>）。
///
/// 关键点：它必须**压过用户的总闸**（否则"用户在设置页开着 EC"就能绕过固件漂移的保护），
/// 且拒绝理由要和"用户自己关了 EC"分得开 —— 否则用户会去设置页找一个根本没关的开关。
/// </summary>
public sealed class DeviceReadOnlyTests
{
    private static JsonObject Nl5Ident => new()
    {
        ["system_vendor"] = "Colorful",
        ["system_product"] = "Colorful G16 Pro",
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
    };

    [Fact]
    public void 保护性只读会关掉写入口_并给出自己的理由()
    {
        var dev = DeviceResolver.Resolve(Nl5Ident);
        Assert.True(dev.WritesAllowed);          // 前提：本机档案本来是能写的

        var ro = dev.WithReadOnly("BIOS 已更新：写入已自动关闭");
        Assert.False(ro.WritesAllowed);
        Assert.Equal("BIOS 已更新：写入已自动关闭", ro.DenyHint());
        Assert.True(dev.WritesAllowed);          // 原实例不受影响（不可变）
    }

    [Fact]
    public void 保护性只读压过用户总闸_且切换总闸不会丢()
    {
        var dev = DeviceResolver.Resolve(Nl5Ident).WithReadOnly("固件漂移");
        Assert.False(dev.WithEcOverride(true).WritesAllowed);    // 用户强行打开也不行
        Assert.Equal("固件漂移", dev.WithEcOverride(true).DenyHint());
    }

    [Fact]
    public void 解除只读后回到档案原本的许可()
    {
        var dev = DeviceResolver.Resolve(Nl5Ident).WithReadOnly("固件漂移");
        Assert.True(dev.WithReadOnly(null).WritesAllowed);
    }
}

/// <summary>
/// 两条新判据（固件漂移 / EC 设定被外部改写）在判定器里的行为。
/// </summary>
public sealed class GuardDriftTests
{
    private static GuardSample S(string? fw = null, string? ec = null)
        => new(null, null, null, null, false, null, false, null, null, true, true, 0, false, 0, fw, ec);

    [Fact]
    public void 固件漂移抬成告警_并带出原因()
    {
        var w = new GuardWatch();
        var r = w.Update(0, S(fw: "BIOS 已更新（档案标定于 A，现在是 B）"));

        var a = Assert.Single(r.Active);
        Assert.Equal(GuardCodes.FirmwareDrift, a.Code);
        Assert.Equal(GuardSeverity.Warn, a.Severity);
        Assert.Contains("档案标定于 A", a.Detail);
    }

    [Fact]
    public void EC设定被改写只是提示级别()
    {
        var w = new GuardWatch();
        var r = w.Update(0, S(ec: "性能模式从 2 变成 3"));

        var a = Assert.Single(r.Active);
        Assert.Equal(GuardCodes.EcDrift, a.Code);
        Assert.Equal(GuardSeverity.Info, a.Severity);   // 用户按 Fn+3 也会命中，不该报警告
    }

    [Fact]
    public void 漂移消失后告警会自己清掉()
    {
        var w = new GuardWatch { Policy = new GuardPolicy { ClearSeconds = 1 } };
        w.Update(0, S(fw: "变了"));

        // 恢复也要"连续成立"：第一次不满足只开始计时，过了 ClearSeconds 才真的清
        Assert.NotEmpty(w.Update(2, S()).Active);
        var r = w.Update(3.5, S());
        Assert.Empty(r.Active);
        Assert.Contains(GuardCodes.FirmwareDrift, r.Cleared);
    }
}
