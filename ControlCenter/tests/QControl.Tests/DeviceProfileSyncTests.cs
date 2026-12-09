using QControl.Core.Data;

namespace QControl.Tests;

/// <summary>
/// 两处机型档案必须**逐字节一致**。
///
/// <para>
/// 为什么会有两处（都不是冗余）：
/// <c>ControlCenter/devices/</c> 是源码目录里跑调试实例时的档案目录（见 docs/DEVICES.md），
/// <c>src/QControl.Core/Data/devices/</c> 是发版时**嵌进程序**的那份（csproj 的
/// <c>EmbeddedResource</c>）。两边没有构建期联动 —— 改了一处忘了另一处，
/// 调试时一切正常、发版包里却悄悄带着旧档案，而这种错只有在用户机器上才暴露。
/// </para>
/// </summary>
public sealed class DeviceProfileSyncTests
{
    private static string[] Names(string dir)
        => Directory.GetFiles(dir, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void 两处机型档案文件清单一致()
    {
        var author = Names(RepoPaths.In("ControlCenter", "devices"));
        var embedded = Names(RepoPaths.In("ControlCenter", "src", "QControl.Core", "Data", "devices"));

        Assert.NotEmpty(author);
        Assert.Equal(author, embedded);
    }

    [Fact]
    public void 两处机型档案内容逐字节一致()
    {
        var authorDir = RepoPaths.In("ControlCenter", "devices");
        var embeddedDir = RepoPaths.In("ControlCenter", "src", "QControl.Core", "Data", "devices");

        foreach (var name in Names(authorDir))
        {
            var a = File.ReadAllBytes(Path.Combine(authorDir, name));
            var b = File.ReadAllBytes(Path.Combine(embeddedDir, name));
            Assert.True(a.AsSpan().SequenceEqual(b),
                $"{name} 两处内容不一致：改完 ControlCenter/devices/ 之后要把同一份同步到 "
                + "src/QControl.Core/Data/devices/（发版嵌的是后者）。");
        }
    }

    [Fact]
    public void 源码目录里的每一份都真的被嵌进了程序()
    {
        var author = Names(RepoPaths.In("ControlCenter", "devices"));
        var embedded = EmbeddedData.List("devices")
            .Select(p => p.Split('/').Last())
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(author, embedded);
    }
}
