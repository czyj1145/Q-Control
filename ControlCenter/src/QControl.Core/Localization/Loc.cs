using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QControl.Core.Localization;

/// <summary>界面语言（简体 / 繁体中文都走中文界面；其余语言走英文）。</summary>
public enum UiLanguage
{
    Zh,
    En,
}

/// <summary>
/// 进程级界面文案本地化。
///
/// 为什么不用 resx：界面文案原本是 C# / XAML 里的中文字面量，逐条抽 resx 工程量大、
/// 还容易漏；这里以**中文原文为 key** 查英文词典，中文模式原样返回，英文模式命中则替换。
/// 词典是嵌入资源 <c>Localization/loc.en.json</c>，随 Core 一起走。
///
/// 匹配顺序：
///   1. 精确匹配（静态整句）
///   2. 模板匹配（插值字符串把洞归一成 <c>{0}</c> / <c>{1}</c>，运行时按捕获组回填）
///   3. 短语替换（<c>phrases</c> 表，兜底后端拼出来的长句）
/// 都没有命中就原样返回 —— 宁可见到一条中文，也不能吞字或抛异常。
/// </summary>
public static class Loc
{
    public const string SettingAuto = "auto";
    public const string SettingZh = "zh";
    public const string SettingEn = "en";

    private static readonly object Gate = new();
    private static Dictionary<string, string> _strings = new(StringComparer.Ordinal);
    // 中文 XAML 只需要稳定键，独立加载以免连带常驻整个英文词典和模板。
    private static readonly Lazy<Dictionary<string, (string Zh, string En)>> Keys = new(LoadKeys);
    // 仅在前缀命中时创建正则，避免常驻所有模板或反复挤占全局正则缓存。
    private sealed class Template(string pattern, string en, string prefix)
    {
        public readonly string Prefix = prefix;
        public readonly string English = en;
        public readonly int Length = pattern.Length;
        public readonly Lazy<Regex> Matcher = new(() => new Regex(pattern, RegexOptions.Singleline));
    }

    private static List<Template> _rules = new();
    private static List<(string Zh, string En)> _phrases = new();
    private static volatile bool _loaded;

    // 英文结果缓存：界面每秒刷新会对同一批文案反复调用 Loc.T，模板/短语匹配是线性扫描，
    // 缓存后热路径只做一次字典查找。设上限，避免动态文案把内存撑大。
    private const int CacheLimit = 2048;
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);
    internal static int CacheCount => Cache.Count;
    internal static bool IsCached(string text) => Cache.ContainsKey(text);

    /// <summary>当前生效的界面语言。默认中文，AppState 构造时按配置/系统语言重设。</summary>
    public static UiLanguage Current { get; private set; } = UiLanguage.Zh;

    public static bool IsEnglish => Current == UiLanguage.En;

    /// <summary>语言切换后触发（设置页写回配置后，界面会话据此重建）。</summary>
    public static event Action? Changed;

    /// <summary>配置值归一：只认 auto / zh / en，其余一律 auto。</summary>
    public static string NormalizeSetting(string? raw)
        => raw is SettingZh or SettingEn ? raw : SettingAuto;

    /// <summary>
    /// 解析生效语言：
    ///   · 显式 zh / en 按配置；
    ///   · auto 时看系统 UI 语言 —— 中文（含繁中：zh-CN / zh-TW / zh-HK / zh-Hans / zh-Hant …）
    ///     用中文，其它任何语言都用英文。
    /// </summary>
    public static UiLanguage Resolve(string? setting, CultureInfo? culture = null)
    {
        var s = NormalizeSetting(setting);
        if (s == SettingZh) return UiLanguage.Zh;
        if (s == SettingEn) return UiLanguage.En;
        return IsChinese(culture ?? CultureInfo.CurrentUICulture) ? UiLanguage.Zh : UiLanguage.En;
    }

    /// <summary>是不是中文文化（沿父链认 zh，覆盖简中 / 繁中 / 新加坡 / 港澳台等）。</summary>
    public static bool IsChinese(CultureInfo? culture)
    {
        for (var c = culture; c is not null && !string.IsNullOrEmpty(c.Name); c = c.Parent)
        {
            if (c.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>按配置（或显式语言）切换当前语言；变了才触发 Changed。</summary>
    public static void Configure(string? setting, CultureInfo? culture = null)
    {
        var next = Resolve(setting, culture);
        if (next == Current) return;
        Current = next;
        Changed?.Invoke();
    }

    /// <summary>测试 / 截图用：直接指定生效语言。</summary>
    public static void Use(UiLanguage language)
    {
        if (language == Current) return;
        Current = language;
        Changed?.Invoke();
    }

    public static bool HasCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
            if (ch is >= '\u4e00' and <= '\u9fff'
                or >= '\u3000' and <= '\u303f'
                or >= '\uff00' and <= '\uffef') return true;
        return false;
    }

    /// <summary>翻译一段文案：中文模式原样返回；英文模式查词典，查不到原样返回。</summary>
    public static string T(string? text) => TranslateIn(Current, text);

    /// <summary>按指定语言翻译，不改进程级 Current（纯函数，测试用）。</summary>
    public static string TranslateIn(UiLanguage language, string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (language != UiLanguage.En || !HasCjk(text)) return text;
        EnsureLoaded();
        // 精确译文已有词典持有，只缓存需要扫描模板或短语的结果。
        if (_strings.TryGetValue(text, out var exact)) return exact;
        if (Cache.TryGetValue(text, out var cached)) return cached;
        var translated = TranslateDynamic(text, depth: 0);
        if (Cache.Count < CacheLimit) Cache.TryAdd(text, translated);
        return translated;
    }

    /// <summary>按稳定 key 取词（XAML 里难转义的文案用；中文模式返回原文）。</summary>
    public static string TKey(string key)
    {
        if (!Keys.Value.TryGetValue(key, out var pair)) return key;
        return Current == UiLanguage.En ? pair.En : pair.Zh;
    }

    private static string TranslateDynamic(string text, int depth)
    {
        // 2) 模板匹配：把 {0} / {1} 当捕获组
        foreach (var rule in _rules)
        {
            if (!text.StartsWith(rule.Prefix, StringComparison.Ordinal)) continue;
            var m = rule.Matcher.Value.Match(text);
            if (!m.Success) continue;
            var en = rule.English;
            var args = new object[m.Groups.Count - 1];
            for (var i = 1; i < m.Groups.Count; i++)
            {
                var cap = m.Groups[i].Value;
                // 捕获到的值本身可能还是中文（如「已切换：{模式名}」），最多再翻一层
                args[i - 1] = depth < 2 && HasCjk(cap) ? (_strings.TryGetValue(cap, out var nested) ? nested : TranslateDynamic(cap, depth + 1)) : cap;
            }
            try { return string.Format(CultureInfo.InvariantCulture, en, args); }
            catch (FormatException) { return en; }
        }

        // 3) 短语替换兜底（长短语优先；只处理仍有中文的串）
        if (_phrases.Count > 0)
        {
            var s = text;
            foreach (var (zh, en) in _phrases)
            {
                if (s.Contains(zh, StringComparison.Ordinal)) s = s.Replace(zh, en, StringComparison.Ordinal);
            }
            if (!ReferenceEquals(s, text) && !string.Equals(s, text, StringComparison.Ordinal)) return s;
        }
        return text;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            try
            {
                using var stream = Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("ccloc/en.json.gz");
                if (stream is not null)
                {
                    using var doc = JsonDocument.Parse(ReadResource(stream));
                    LoadDocument(doc.RootElement);
                }
            }
            catch
            {
                // 词典坏了也不能让界面起不来：退回原文
                _strings = new(StringComparer.Ordinal);
                _rules = new();
                _phrases = new();
            }
            _loaded = true;
        }
    }

    // 嵌入资源只读一次，避免共享数组池长期保留整份词典的读取缓冲。
    // 构建期 gzip 压缩（ccloc/en.json.gz）；认 gzip 魔数透明解压，明文资源也兼容。
    private static byte[] ReadResource(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        if (bytes.Length < 2 || bytes[0] != 0x1F || bytes[1] != 0x8B) return bytes;
        using var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gz.CopyTo(plain);
        return plain.ToArray();
    }

    private static Dictionary<string, (string Zh, string En)> LoadKeys()
    {
        var keys = new Dictionary<string, (string Zh, string En)>(StringComparer.Ordinal);
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ccloc/en.json.gz");
            if (stream is null) return keys;
            // 中文界面只解析 keys，跳过数千条英文翻译的 DOM 索引。
            var reader = new Utf8JsonReader(ReadResource(stream));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return keys;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("keys"u8)) break;
                reader.Skip();
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return keys;
            using var doc = JsonDocument.ParseValue(ref reader);
            keys.EnsureCapacity(doc.RootElement.GetPropertyCount());
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var arr = p.Value;
                if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 2) continue;
                keys[p.Name] = (arr[0].GetString() ?? "", arr[1].GetString() ?? "");
            }
        }
        catch { keys.Clear(); } // 资源损坏时仍显示原键
        return keys;
    }

    private static void LoadDocument(JsonElement root)
    {
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var rules = new List<Template>();
        var phrases = new List<(string Zh, string En)>();

        if (root.TryGetProperty("strings", out var sEl) && sEl.ValueKind == JsonValueKind.Object)
        {
            strings.EnsureCapacity(sEl.GetPropertyCount());
            foreach (var p in sEl.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var en = p.Value.GetString() ?? "";
                var zh = p.Name;
                if (zh.Length != 0) strings[zh] = en;
            }
        }

        if (root.TryGetProperty("phrases", out var phEl) && phEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in phEl.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var zh = p.Name;
                var en = p.Value.GetString() ?? "";
                if (zh.Length < 2) continue;
                phrases.Add((zh, en));
            }
            phrases.Sort((a, b) => b.Zh.Length.CompareTo(a.Zh.Length));
        }

        // 模板：key 里带 {0} / {1} … 的（非插值 format 串也会进这里，但精确匹配优先）
        foreach (var (zh, en) in strings)
        {
            if (!Regex.IsMatch(zh, @"\{\d+\}")) continue;
            rules.Add(new Template(TemplatePattern(zh), en, zh[..zh.IndexOf('{')]));
        }
        // 字面量长的先试，避免 "共 {0} 项" 抢了更具体模板的匹配
        rules.Sort((a, b) => b.Length.CompareTo(a.Length));

        _strings = strings;
        _rules = rules;
        _phrases = phrases;
    }

    private static string TemplatePattern(string template)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                var j = template.IndexOf('}', i + 1);
                if (j > i + 1 && int.TryParse(template.AsSpan(i + 1, j - i - 1), out _))
                {
                    sb.Append("(.+?)");
                    i = j + 1;
                    continue;
                }
            }
            sb.Append(Regex.Escape(template[i].ToString()));
            i++;
        }
        sb.Append('$');
        return sb.ToString();
    }

    /// <summary>测试用：词典里有没有这条（不改变语言）。</summary>
    public static bool HasEntry(string zh)
    {
        EnsureLoaded();
        return _strings.ContainsKey(zh) || (Regex.IsMatch(zh, @"\{\d+\}")
            && _strings.Keys.Any(k => Regex.IsMatch(zh, TemplatePattern(k), RegexOptions.Singleline)));
    }
}
