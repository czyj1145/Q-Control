using System.Text;
using QControl.Core.Data;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 正式机型档案的**唯一来源**是 <c>ControlCenter/devices/*.json</c>。
///
/// <para>
/// <c>QControl.Core.csproj</c> 直接把这些文件作为嵌入资源编进程序（逻辑名
/// <c>ccdata/devices/&lt;文件名&gt;</c>），不再在 <c>src/QControl.Core/Data/devices/</c>
/// 保留一份编译副本。这里验证源目录的每一份都被正确嵌入，防止漏打包、改名或内容漂移。
/// </para>
/// </summary>
public sealed class DeviceProfileSyncTests
{
    private static string SourceDir => RepoPaths.In("ControlCenter", "devices");

    private static string[] Names(string dir)
        => Directory.GetFiles(dir, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;

    [Fact]
    public void 源目录的档案清单与嵌入资源一致()
    {
        var source = Names(SourceDir);
        var embedded = EmbeddedData.List("devices")
            .Select(p => p.Split('/').Last())
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(source);
        Assert.Equal(source, embedded);
    }

    [Fact]
    public void 源目录的每份档案内容与嵌入资源一致()
    {
        foreach (var name in Names(SourceDir))
        {
            var source = File.ReadAllText(Path.Combine(SourceDir, name), Encoding.UTF8);
            var embedded = EmbeddedData.ReadText("devices/" + name);
            Assert.True(source == embedded,
                $"{name} 的嵌入内容与 ControlCenter/devices/{name} 不一致：检查 QControl.Core.csproj 的 "
                + "EmbeddedResource 是否直接引用源目录。");
        }
    }

    [Fact]
    public void 不再保留编译副本目录()
    {
        Assert.False(Directory.Exists(RepoPaths.In("ControlCenter", "src", "QControl.Core", "Data", "devices")),
            "src/QControl.Core/Data/devices/ 已是冗余副本；正式档案只维护 ControlCenter/devices/。");
    }

    [Fact]
    public void 安装版与绿色版布局的本机采集档案都能被加载()
    {
        var root = Path.Combine(Path.GetTempPath(), "qcontrol-local-profile-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 安装版 = %ProgramData%\Q-Control\devices；绿色版 = 程序 / model.json 同级 devices。
            var installed = Path.Combine(root, "ProgramData", "Q-Control", "devices");
            var portable = Path.Combine(root, "portable", "devices");
            Directory.CreateDirectory(installed);
            Directory.CreateDirectory(portable);

            const string captured = """{"id":"local-captured","name":"本机采集档案","priority":50,"verified":false}""";
            File.WriteAllText(Path.Combine(installed, "local-captured.json"), captured, Encoding.UTF8);
            File.WriteAllText(Path.Combine(portable, "local-captured.json"), captured, Encoding.UTF8);

            foreach (var dir in new[] { installed, portable })
            {
                var profiles = DeviceProfile.LoadAll(dir);
                var mine = profiles.Single(p => p.Id == "local-captured");
                Assert.True(mine.FromUser);
                Assert.Equal(DeviceProfile.UserPriorityFloor, mine.Priority);
                // 内嵌正式档案一个不少，本机采集档案只是追加进来。
                Assert.Equal(Names(SourceDir).Length + 1, profiles.Count);
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
