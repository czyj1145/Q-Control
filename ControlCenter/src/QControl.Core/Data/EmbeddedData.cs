using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QControl.Core.Data;

/// <summary>
/// 嵌入资源里的数据文件（`Data/*.json` + `devices/*.json`）。
///
/// 这些 json 是默认配置与正式机型档案的唯一真源；构建时由 `scripts\pack-ccdata.cs`
/// 合并压成一个 Brotli 资源 `ccdata.bundle.br`，运行时一次解压成相对路径 → 原文表。
/// 已压缩数据不能再被分发 zip 压小，比逐份明文嵌入省约 68 KB。
/// </summary>
public static class EmbeddedData
{
    private const string BundleResource = "ccdata.bundle.br";

    private static readonly Assembly Asm = typeof(EmbeddedData).Assembly;
    private static readonly Lazy<Dictionary<string, string>> Index = new(Build);

    private static Dictionary<string, string> Build()
    {
        using var s = Asm.GetManifestResourceStream(BundleResource)
            ?? throw new FileNotFoundException($"嵌入数据包缺失：{BundleResource}（检查 Core.csproj 的 EmbeddedResource）");
        using var br = new BrotliStream(s, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        br.CopyTo(ms);
        var bytes = ms.GetBuffer();
        int length = (int)ms.Length;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        while (pos < length)
        {
            int nul = Array.IndexOf(bytes, (byte)0, pos, length - pos);
            if (nul < 0 || nul + 5 > length)
                throw new InvalidDataException($"{BundleResource} 格式损坏（条目头不完整）");
            var name = Encoding.UTF8.GetString(bytes, pos, nul - pos);
            pos = nul + 1;
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos, 4));
            pos += 4;
            if (size < 0 || pos + size > length)
                throw new InvalidDataException($"{BundleResource} 格式损坏（条目 {name} 长度越界）");
            map[name] = Encoding.UTF8.GetString(bytes, pos, size);
            pos += size;
        }
        return map;
    }

    /// <summary>读原始文本。名字用相对路径，如 `limits.json` / `devices/quanta-nl5.json`。</summary>
    public static string ReadText(string relativePath)
    {
        var key = relativePath.Replace('\\', '/');
        if (!Index.Value.TryGetValue(key, out var text))
        {
            throw new FileNotFoundException(
                $"嵌入数据缺失：{relativePath}。已嵌入 [{string.Join(", ", Index.Value.Keys)}]。"
                + $"检查 Data\\ccdata.br 是否由 scripts\\pack-ccdata.cs 与源目录同步。");
        }
        return text;
    }

    public static JsonNode ReadNode(string relativePath)
        => JsonNode.Parse(ReadText(relativePath))
           ?? throw new InvalidDataException($"{relativePath} 解析为 null");

    public static JsonObject ReadObject(string relativePath)
        => ReadNode(relativePath) as JsonObject
           ?? throw new InvalidDataException($"{relativePath} 根不是对象");

    /// <summary>列出某个前缀下的所有文件（用于发现 devices/*.json）。</summary>
    public static IEnumerable<string> List(string prefix)
    {
        var p = prefix.Replace('\\', '/').TrimEnd('/');
        if (p.Length == 0)
            return Index.Value.Keys.OrderBy(k => k, StringComparer.Ordinal);
        p += "/";
        return Index.Value.Keys.Where(k => k.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                               .OrderBy(k => k, StringComparer.Ordinal);
    }

    /// <summary>对外序列化选项：不转义中文（原样输出中文，不转义）。</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };
}
