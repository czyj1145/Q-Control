using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using QControl.Hal.PawnIo;

namespace QControl.App.Tests;

/// <summary>
/// PawnIO 模块必须逐字节等于官方原件：嵌入前合并 Brotli 压缩只为省体积，
/// 任何字节漂移都会让驱动拒载（签名对不上）。这里直接比对解压结果与源文件。
/// </summary>
public class PawnIoModuleBundleTests
{
    private static string SourceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException("找不到仓库根（ControlCenter/QControl.slnx）");
        return Path.Combine(dir.FullName, "ControlCenter", "src", "QControl.Hal", "PawnIo", "Modules");
    }

    [Fact]
    public void 解压后的六份模块与官方原件逐字节一致()
    {
        var src = SourceDir();
        using var s = typeof(PawnIo).Assembly
            .GetManifestResourceStream("QControl.Hal.PawnIo.Modules.bundle.br");
        Assert.NotNull(s);

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using (var br = new BrotliStream(s, CompressionMode.Decompress))
        using (var r = new BinaryReader(br, Encoding.UTF8))
        {
            var count = r.ReadInt32();
            for (var i = 0; i < count; i++)
                map[r.ReadString()] = r.ReadBytes(r.ReadInt32());
        }

        var files = Directory.GetFiles(src, "*.bin");
        Assert.Equal(files.Length, map.Count);
        Assert.True(map.Count >= 6);
        // 键必须与 PawnIo.LoadModule("IntelMSR") 的入参一致（不带 .bin）；写成文件名时
        // 六个模块全查不到，PawnIO 整体不可用（2027-01-01 显卡超频卡缺热点温度即此）。
        Assert.Equal(
            new[] { "IntelMCHBAR", "IntelMSR", "IntelPCHThermal", "LpcACPIEC", "Nvidia", "RyzenSMU" },
            map.Keys.OrderBy(x => x, StringComparer.Ordinal));
        foreach (var f in files)
        {
            var moduleName = Path.GetFileNameWithoutExtension(f);
            Assert.True(map.TryGetValue(moduleName, out var got), $"包内缺少模块 {moduleName}");
            Assert.Equal(File.ReadAllBytes(f), got);
        }
    }
}
