using System.Text;
using QControl.Core.Data;

namespace QControl.Tests;

/// <summary>
/// 压缩数据包 <c>src/QControl.Core/Data/ccdata.br</c> 必须与源文件逐字节同步。
/// 改了 Data/*.json 或 devices/*.json 却忘了重跑 scripts/pack-ccdata.cs 时在这里失败，
/// 避免程序带着旧默认配置或旧机型档案发布。
/// </summary>
public sealed class CcDataBundleTests
{
    private static string DataDir => RepoPaths.In("ControlCenter", "src", "QControl.Core", "Data");
    private static string DevicesDir => RepoPaths.In("ControlCenter", "devices");

    private static Dictionary<string, string> SourceFiles()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(DataDir, "*.json"))
            map[Path.GetFileName(file)] = File.ReadAllText(file, Encoding.UTF8);
        foreach (var file in Directory.GetFiles(DevicesDir, "*.json"))
            map["devices/" + Path.GetFileName(file)] = File.ReadAllText(file, Encoding.UTF8);
        return map;
    }

    [Fact]
    public void 嵌入清单与源目录一致()
    {
        var source = SourceFiles().Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var embedded = EmbeddedData.List("").ToArray();
        Assert.Equal(source, embedded);
    }

    [Fact]
    public void 每条嵌入数据与源文件逐字节一致()
    {
        foreach (var (name, text) in SourceFiles())
        {
            Assert.True(text == EmbeddedData.ReadText(name),
                $"{name} 与 ccdata.br 里的版本不一致：重跑 dotnet run scripts/pack-ccdata.cs -- ControlCenter");
        }
    }
}
