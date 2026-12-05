using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// 「原厂占用 EC」判定（纯逻辑：只吃一份进程名，不枚举进程、不碰硬件）。
///
/// 要守住的三件事：
///   ① 原厂碰 EC 的那几只（界面 / daemon / CDSosrv）在跑 ⇒ 必须拦；
///   ② 只是 OSD 那两只在跑 ⇒ **不许**拦（本机就一直这样，拦了等于把正常机器变只读）；
///   ③ 大小写、重复、空串都不能影响结论（快照里的名字是真实大小写，名单是全小写）。
/// </summary>
public sealed class EcContentionTests
{
    [Fact]
    public void 没有原厂进程时不拦()
    {
        Assert.Null(EcContention.Reason([]));
        Assert.Null(EcContention.Reason(["QControl.exe", "explorer.exe"]));
    }

    [Fact]
    public void 只有提示条OSD在跑时不拦()
    {
        // 本机现场：原厂 OSD 服务常驻（HkeyOSDSvis / HkeyUserPS），与控制中心共存无碍。
        Assert.Null(EcContention.Reason(["HkeyOSDSvis.exe", "HkeyUserPS.exe"]));
    }

    [Theory]
    [InlineData("ControlCenter.exe")]
    [InlineData("ControlCenterDaemon.exe")]
    [InlineData("CDSOSrv.exe")]
    public void 碰EC的原厂进程在跑就拦(string name)
    {
        var why = EcContention.Reason([name]);
        Assert.NotNull(why);
        Assert.Contains(name, why);
        Assert.Contains("EC", why);
    }

    [Fact]
    public void 大小写与重复不影响结论()
    {
        var why = EcContention.Reason(["controlcenterdaemon.EXE", "ControlCenterDaemon.exe", " "]);
        Assert.NotNull(why);
        // 同一个进程只报一次，别把名字列成一串重复
        Assert.Equal(1, CountOccurrences(why!, "controlcenterdaemon", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void 多只在跑时全部列出来()
    {
        var why = EcContention.Reason(["ControlCenter.exe", "CDSOSrv.exe"]);
        Assert.NotNull(why);
        Assert.Contains("ControlCenter.exe", why);
        Assert.Contains("CDSOSrv.exe", why);
    }

    [Fact]
    public void 名单里只有碰EC的三只()
    {
        Assert.Equal(3, EcContention.EcClients.Length);
        Assert.DoesNotContain("hkeyosdsvis.exe", EcContention.EcClients);
        Assert.DoesNotContain("hkeyuserps.exe", EcContention.EcClients);
    }

    private static int CountOccurrences(string haystack, string needle, StringComparison cmp)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, cmp); i >= 0; i = haystack.IndexOf(needle, i + 1, cmp)) n++;
        return n;
    }
}
