// 把 QControl.Core 的嵌入数据（Data/*.json + devices/*.json）合并打包成 Brotli 资源。
//
// 为什么合并后整包压而不是逐文件压：12 份机型档案字段结构高度同构，Brotli 跨文件
// 共享字典后比逐份压小得多（实测 93,062 → 24,282 字节，逐份 gzip 是 45,999）。
// 已压缩的数据无法再被 zip 二次压小，省下的字节直接体现在 QControl.Core.dll、
// 绿色版 zip 与安装包里。
//
// 二进制格式（解压后，确定性顺序）：
//   UTF-8 相对路径 + '\0' + 4 字节小端内容长度 + UTF-8 原始内容，循环至流末尾。
// 路径用 '/' 分隔：Data 下的文件是 "limits.json"，机型档案是 "devices/quanta-nl5.json"。
// 逐字节保留原文，EmbeddedData.ReadText 的对外语义不变。
//
// 用法（仓库根目录）：
//   dotnet run ControlCenter/scripts/pack-ccdata.cs -- ControlCenter
// 改了 Data/*.json 或 devices/*.json 后重跑并提交 src/QControl.Core/Data/ccdata.br；
// 忘了重跑时 CcDataBundleTests 会逐字节比对源目录并失败。
using System.IO.Compression;
using System.Text;

if (args.Length != 1)
{
    Console.Error.WriteLine("用法：dotnet run pack-ccdata.cs -- <ControlCenter 目录>");
    return 2;
}

var root = Path.GetFullPath(args[0]);
var dataDir = Path.Combine(root, "src", "QControl.Core", "Data");
var devicesDir = Path.Combine(root, "devices");
var dst = Path.Combine(dataDir, "ccdata.br");

// .gitattributes 规定文本源统一 LF，但 Windows 上的编辑工具可能把工作区写成 CRLF；
// 打包前统一把 CRLF 归一化成 LF，使产出只取决于入库的 blob 内容，与本机换行无关。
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

var entries = new List<(string Name, byte[] Content)>();
foreach (var file in Directory.GetFiles(dataDir, "*.json"))
    entries.Add((Path.GetFileName(file).Replace('\\', '/'), ReadLf(file)));
foreach (var file in Directory.GetFiles(devicesDir, "*.json"))
    entries.Add(("devices/" + Path.GetFileName(file).Replace('\\', '/'), ReadLf(file)));
entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

using (var raw = new MemoryStream())
{
    foreach (var (name, content) in entries)
    {
        raw.Write(Encoding.UTF8.GetBytes(name));
        raw.WriteByte(0);
        raw.Write(BitConverter.GetBytes(content.Length));
        raw.Write(content);
    }

    var plain = raw.ToArray();
    using (var output = File.Create(dst))
    using (var br = new BrotliStream(output, CompressionLevel.SmallestSize))
        br.Write(plain);

    // 立刻解压回读校验：写截断了、格式错了要在这里报，而不是等程序启动时才发现档案缺失。
    using var input = File.OpenRead(dst);
    using var de = new BrotliStream(input, CompressionMode.Decompress);
    using var back = new MemoryStream();
    de.CopyTo(back);
    if (!back.ToArray().AsSpan().SequenceEqual(plain))
    {
        Console.Error.WriteLine("校验失败：解压结果与打包内容不一致");
        return 1;
    }

    Console.WriteLine($"{entries.Count} 份 JSON，原文 {plain.Length} 字节 → {Path.GetFileName(dst)} {new FileInfo(dst).Length} 字节");
}
return 0;
