using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QControl.Shared;

/// <summary>
/// 安装器 / 绿色版引导器的轻量本地化（net48 不能引用 net10 的 QControl.Core）。
/// 与主程序的 Loc 同一套口径：中文（含繁中）→ 中文，其余语言 → 英文；
/// 中文原文为 key 查英文词典，插值模板按 {0}/{1} 捕获回填。
/// </summary>
public static class UiLoc
{
    public enum Lang { Zh, En }

    private static readonly object Gate = new object();
    private static bool _loaded;
    private static Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.Ordinal);
    private static Dictionary<string, string> _zhKeys = new Dictionary<string, string>(StringComparer.Ordinal);
    private static Dictionary<string, string> _enKeys = new Dictionary<string, string>(StringComparer.Ordinal);
    private static List<KeyValuePair<Regex, string>> _rules = new List<KeyValuePair<Regex, string>>();

    public static Lang Current { get; private set; } = Lang.Zh;

    public static bool IsEnglish => Current == Lang.En;

    /// <summary>自动识别：系统 UI 语言是中文（zh / zh-CN / zh-TW / zh-Hant …）用中文，否则英文。</summary>
    public static void ConfigureFromSystem(CultureInfo? culture = null)
    {
        // 调试 / 截图可强制指定：QCONTROL_LANG=en|zh
        var forced = Environment.GetEnvironmentVariable("QCONTROL_LANG");
        if (string.Equals(forced, "en", StringComparison.OrdinalIgnoreCase)) { Current = Lang.En; return; }
        if (string.Equals(forced, "zh", StringComparison.OrdinalIgnoreCase)) { Current = Lang.Zh; return; }
        var c = culture ?? CultureInfo.CurrentUICulture;
        Current = IsChinese(c) ? Lang.Zh : Lang.En;
    }

    public static bool IsChinese(CultureInfo? culture)
    {
        for (var c = culture; c != null && !string.IsNullOrEmpty(c.Name); c = c.Parent)
        {
            if (string.Equals(c.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string T(string? text)
    {
        if (text == null || text.Length == 0) return text ?? "";
        if (Current != Lang.En || !HasCjk(text)) return text;
        return Translate(text, 0);
    }

    public static string TKey(string key)
    {
        EnsureLoaded();
        if (Current == Lang.En)
            return _enKeys.TryGetValue(key, out var en) ? en : key;
        return _zhKeys.TryGetValue(key, out var zh) ? zh : key;
    }

    private static bool HasCjk(string s)
    {
        foreach (var ch in s)
            if ((ch >= '\u4e00' && ch <= '\u9fff')
                || (ch >= '\u3000' && ch <= '\u303f')
                || (ch >= '\uff00' && ch <= '\uffef')) return true;
        return false;
    }

    private static string Translate(string text, int depth)
    {
        EnsureLoaded();
        if (_strings.TryGetValue(text, out var exact)) return exact;
        foreach (var rule in _rules)
        {
            var m = rule.Key.Match(text);
            if (!m.Success) continue;
            var args = new object[m.Groups.Count - 1];
            for (var i = 1; i < m.Groups.Count; i++)
            {
                var cap = m.Groups[i].Value;
                args[i - 1] = depth < 2 && HasCjk(cap) ? Translate(cap, depth + 1) : cap;
            }
            try { return string.Format(CultureInfo.InvariantCulture, rule.Value, args); }
            catch (FormatException) { return rule.Value; }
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
                var sp = UiLocData.StringPairs;
                for (var i = 0; i + 1 < sp.Length; i += 2)
                    if (sp[i].Length > 0) _strings[sp[i]] = sp[i + 1];

                var kt = UiLocData.KeyTriples;
                for (var i = 0; i + 2 < kt.Length; i += 3)
                {
                    _zhKeys[kt[i]] = kt[i + 1];
                    _enKeys[kt[i]] = kt[i + 2];
                }

                foreach (var kv in _strings)
                {
                    if (!Regex.IsMatch(kv.Key, @"\{\d+\}")) continue;
                    var rx = BuildTemplateRegex(kv.Key);
                    if (rx != null) _rules.Add(new KeyValuePair<Regex, string>(rx, kv.Value));
                }
                _rules.Sort((a, b) => b.Key.ToString().Length.CompareTo(a.Key.ToString().Length));
            }
            catch
            {
                _strings = new Dictionary<string, string>(StringComparer.Ordinal);
                _zhKeys = new Dictionary<string, string>(StringComparer.Ordinal);
                _enKeys = new Dictionary<string, string>(StringComparer.Ordinal);
                _rules = new List<KeyValuePair<Regex, string>>();
            }
            _loaded = true;
        }
    }

    private static Regex? BuildTemplateRegex(string template)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                var j = template.IndexOf('}', i + 1);
                int n;
                if (j > i + 1 && int.TryParse(template.Substring(i + 1, j - i - 1), out n))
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
        try { return new Regex(sb.ToString(), RegexOptions.Singleline); }
        catch { return null; }
    }
}
