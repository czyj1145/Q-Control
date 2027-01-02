// 把 en.json 压成 Brotli（en.json.br），供 QControl.Core 以 ccloc/en.json.br 嵌入。
//
// 为什么不是构建期自动生成（以前是 gzip）：构建脚本跑在 Windows PowerShell 5.1 上，
// 那套 .NET Framework 4.8 没有 BrotliStream；.NET 10 自己有，所以生成器本身写成
// .NET 10 单文件程序（dotnet run 直接跑 .cs，不需要建工程）。
// Brotli 比 gzip 小：en.json 454 KB → gzip 155 KB → Brotli 113 KB，省下的 42 KB
// 会原样体现在 QControl.Core.dll 以及安装包 / 绿色版里（已压缩数据无法再被 zip 压小）。
//
// 用法（仓库根目录）：
//   dotnet run ControlCenter/scripts/brotli-resource.cs -- ControlCenter/src/QControl.Core/Localization/en.json ControlCenter/src/QControl.Core/Localization/en.json.br
//
// 改了 en.json 后重跑并提交 en.json.br；忘了重跑时 LocalizationCompletenessTests
// 会解压回读比对，直接在测试里失败。
using System.IO.Compression;

if (args.Length != 2)
{
    Console.Error.WriteLine("用法：dotnet run brotli-resource.cs -- <源文件> <目标 .br>");
    return 2;
}

var src = Path.GetFullPath(args[0]);
var dst = Path.GetFullPath(args[1]);
// .gitattributes 规定文本源统一 LF，但 Windows 上的编辑工具可能把工作区写成 CRLF；
// 压缩前按 LF 归一化，使产出只取决于入库的 blob 内容，与本机换行无关。
static byte[] ReadLf(string path)
{
    var bytes = File.ReadAllBytes(path);
    var lf = new List<byte>(bytes.Length);
    for (var i = 0; i < bytes.Length; i++)
    {
        if (bytes[i] == 0x0D && i + 1 < bytes.Length && bytes[i + 1] == 0x0A)
            continue;
        lf.Add(bytes[i]);
    }
    return lf.ToArray();
}

var original = ReadLf(src);

using (var output = File.Create(dst))
using (var br = new BrotliStream(output, CompressionLevel.SmallestSize))
{
    br.Write(original);
}

// 立刻解压回读校验：写截断了/压坏了要在这里报，而不是等界面退回原文。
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

Console.WriteLine($"{Path.GetFileName(src)} {original.Length} 字节 → {Path.GetFileName(dst)} {new FileInfo(dst).Length} 字节");
return 0;
