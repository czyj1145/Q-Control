// 把 PawnIO 官方模块合并压成一个 Brotli 包（pawnio-modules.br），供 QControl.Hal 嵌入。
//
// 本质：6 份 .bin 共 106 KB，官方原件一个字节都不能改（改了签名驱动会拒载），
// 但嵌入资源未压缩，逐份 Brotli 约 12 KB、合并共享字典约 10 KB；运行时解压回
// 完全相同的字节再交给 pawnio_load。源文件仍是唯一真源，不生成物入库。
//
// 格式（小端 BinaryWriter）：int 条数；随后每条 string 模块名（不含 .bin）+ int 长度 + 原始字节。
// 模块名必须与 PawnIo.LoadModule("IntelMSR") 的入参一致 —— 写文件名会带 .bin，运行时一个都查不到。
// 用法（仓库根目录）：
//   dotnet run ControlCenter/scripts/pack-pawnio-modules.cs -- <Modules目录> <目标.br>
using System.IO.Compression;
using System.Text;

if (args.Length != 2)
{
    Console.Error.WriteLine("用法：dotnet run pack-pawnio-modules.cs -- <Modules目录> <目标.br>");
    return 2;
}

var dir = Path.GetFullPath(args[0]);
var dst = Path.GetFullPath(args[1]);
var files = Directory.GetFiles(dir, "*.bin").OrderBy(x => x, StringComparer.Ordinal).ToArray();
if (files.Length == 0)
{
    Console.Error.WriteLine("没找到模块文件：" + dir);
    return 1;
}

using var raw = new MemoryStream();
using (var w = new BinaryWriter(raw, Encoding.UTF8, true))
{
    w.Write(files.Length);
    foreach (var f in files)
    {
        var bytes = File.ReadAllBytes(f);
        w.Write(Path.GetFileNameWithoutExtension(f));
        w.Write(bytes.Length);
        w.Write(bytes);
    }
}

var original = raw.ToArray();
Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
using (var output = File.Create(dst))
using (var br = new BrotliStream(output, CompressionLevel.SmallestSize, true))
{
    br.Write(original);
}

// 回读校验：打包坏了要在构建期报，不能等真机加载模块才失败。
using (var input = File.OpenRead(dst))
using (var br = new BrotliStream(input, CompressionMode.Decompress))
using (var plain = new MemoryStream())
{
    br.CopyTo(plain);
    if (!plain.ToArray().AsSpan().SequenceEqual(original))
    {
        Console.Error.WriteLine("校验失败：解压结果与源文件不一致");
        return 1;
    }
}

Console.WriteLine($"PawnIO 模块 {files.Length} 份 {original.Length} 字节 → {Path.GetFileName(dst)} {new FileInfo(dst).Length} 字节");
return 0;
