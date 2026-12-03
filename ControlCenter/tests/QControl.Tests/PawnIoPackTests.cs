using System.Security.Cryptography;

namespace QControl.Tests;

/// <summary>
/// 随包分发的 PawnIO 驱动包是**字节级**资产，不是源码。
///
/// 官方 `PawnIO.cat` 里存的是 `pawnio.inf` / `PawnIO.sys` 的**逐字节**哈希，
/// Windows 装驱动时会重新算一遍比对。任何一个字节变了（最常见的是被 git 的
/// eol 规范化改掉行尾：官方原件 CRLF 1214 字节，规范化后 LF 只有 1163 字节），
/// `SetupCopyOEMInf` / `UpdateDriverForPlugAndPlayDevices` 直接返回
/// `ERROR_FILE_HASH_NOT_IN_CATALOG (0xE000024B)` ——
/// 表现就是"重装系统后自带 PawnIO 装不上，自己另装一个官方 PawnIO 就好了"
/// （2026-12-03 的真实报障，改坏的就是这个 INF）。
///
/// 所以这里把三个文件的 SHA-256 钉死：谁要是改了换行、补了空格、或者换了官方版本
/// 却没同步常量，测试立刻红。升级驱动包时**三个哈希要一起换**（版本号同步，
/// 见 QControl.Setup.csproj 的 EmbeddedResource 注释）。
/// </summary>
public sealed class PawnIoPackTests
{
    // 官方 PawnIO 2.2.0（DriverVer 03/11/2026,2.2.0.0）原件
    private const string InfSha256 = "7C1C203E13693531243FBEE3CB87D7B79170EAE89F5729B3F41387FE68A54F0B";
    private const string SysSha256 = "FCA6E7D58B0CF38DBB913A2B9E532F48629145D395F454B16A9F58E97B8D3940";
    private const string CatSha256 = "A37D46840280EFEC92063D3A21014C803939E599B4C0DA4A4D063B79EECA9446";

    private static string Path0(string name) => Path.Combine(AppContext.BaseDirectory, "pawnio", name);

    [Theory]
    [InlineData("pawnio.inf", InfSha256, 1214)]
    [InlineData("PawnIO.sys", SysSha256, 136504)]
    [InlineData("PawnIO.cat", CatSha256, 11735)]
    public void 驱动包字节必须与官方原件一致(string name, string expectedSha256, int expectedLength)
    {
        var path = Path0(name);
        Assert.True(File.Exists(path), $"缺文件：{path}（检查测试 csproj 的 pawnio 链接）");

        var bytes = File.ReadAllBytes(path);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));

        Assert.Equal(expectedLength, bytes.Length);
        Assert.Equal(expectedSha256, sha);
    }

    /// <summary>
    /// INF 的行尾必须是 CRLF。
    ///
    /// 单独钉这一条是因为它最容易**悄悄**出事：eol 规范化只改行尾、内容一字不差，
    /// 代码评审看不出来，但哈希就变了。`.gitattributes` 里的 `*.inf -text` 是防线，
    /// 这条测试是报警器。
    /// </summary>
    [Fact]
    public void INF_必须是_CRLF_行尾()
    {
        var text = File.ReadAllText(Path0("pawnio.inf"));
        Assert.Contains("\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty));
    }
}
