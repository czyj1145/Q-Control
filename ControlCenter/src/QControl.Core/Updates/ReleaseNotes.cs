namespace QControl.Core.Updates;

/// <summary>公告里一块的语义 —— 界面按它决定字号、缩进与排距。</summary>
public enum NotesBlockKind
{
    /// <summary>`#` / `##` / `###`，以及发布正文里的 `&lt;summary&gt;`。</summary>
    Heading,

    /// <summary>`- ` / `* ` / `+ ` 列表项（<see cref="NotesBlock.Level"/> 是 1–3 的缩进层级）。</summary>
    Bullet,

    /// <summary>普通段落（含 `&gt;` 引用与有序列表 —— 序号原样留在正文里）。</summary>
    Paragraph,

    /// <summary>``` 围栏里的代码 / 原样文本。</summary>
    Code,
}

/// <summary>一行之内的片段语义。</summary>
public enum NotesSpanKind
{
    Text,

    /// <summary>`**加粗**`（发布正文里拿它当"小标题 + 一句话"的引导词）。</summary>
    Bold,

    /// <summary>`[文字](地址)` 或裸 http(s) 地址；<see cref="NotesSpan.Url"/> 只在能识别出地址时非空。</summary>
    Link,

    /// <summary>`` `行内代码` ``。</summary>
    Code,
}

/// <param name="Kind">片段种类。</param>
/// <param name="Text">**已经去掉标记、解过实体**的文字（界面直接画，别再去解析）。</param>
/// <param name="Url">链接地址；非链接片段为 null。不是 http(s) 的链接也留 null（界面画成纯文字）。</param>
public sealed record NotesSpan(NotesSpanKind Kind, string Text, string? Url = null);

/// <param name="Kind">块种类。</param>
/// <param name="Level">标题 1–3；列表项缩进 1–3；其它恒为 1。</param>
/// <param name="Spans">行内片段（已按顺序排好）。</param>
public sealed record NotesBlock(NotesBlockKind Kind, int Level, IReadOnlyList<NotesSpan> Spans);

/// <summary>
/// 把发布正文（GitHub / Gitee 的 release body）解析成界面能直接画的块与片段。
///
/// 为什么自己写一小段而**不引 Markdown 库**：正文是我们自己按固定版式写的
/// （见仓库发布说明：`## 更新内容` / `### 新增 / 改进 / 修复` / `**短标题.** 一句话` /
/// `- **Windows 安装版** — [文件名](链接)` / `&lt;details&gt;&lt;summary&gt;…`），
/// 只需要认得这几样；引一个完整 Markdown 实现等于为了让一行 `##` 变大而来一整套渲染器，
/// 而且它的 HTML 支持还得再关一遍。认不出的行一律当普通段落画出来 —— **一个字都不丢**。
///
/// ⚠️ 解析器**永不抛异常**：正文来自网络，格式随时可能变（甚至整段 HTML）。
///    最坏情况是把标记当普通文字显示出来，而不是让「更新说明」这个弹窗打不开。
/// ⚠️ 放在 Core 而不是界面层：判定逻辑能被单测钉住（界面项目不进测试工程）。
/// </summary>
public static class ReleaseNotes
{
    /// <summary>
    /// 解析正文。空 / 全空白返回空表（界面自己决定画什么兜底文案）。
    /// </summary>
    public static IReadOnlyList<NotesBlock> Parse(string? markdown)
    {
        var blocks = new List<NotesBlock>();
        if (string.IsNullOrWhiteSpace(markdown)) return blocks;

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var inFence = false;
        var code = new List<string>();

        void FlushCode()
        {
            if (code.Count == 0) return;
            blocks.Add(new NotesBlock(NotesBlockKind.Code, 1,
                [new NotesSpan(NotesSpanKind.Code, string.Join("\n", code))]));
            code.Clear();
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var t = line.TrimStart();

            // ``` 围栏：里面的内容原样保留（围栏行本身不上屏）
            if (t.StartsWith("```", StringComparison.Ordinal))
            {
                if (inFence) FlushCode();
                inFence = !inFence;
                continue;
            }
            if (inFence)
            {
                if (t.Length > 0) code.Add(line);
                continue;
            }

            if (t.Length == 0) continue;

            // <details> / </details> 是发布页的折叠壳：我们没有折叠，直接摊平 ——
            // 里面的内容本来就该看见（"首次启动"那几段）。
            // ⚠️ 先认 summary：发布正文里常见 `<details><summary>…</summary>` 写在同一行，
            //    先按 details 跳过就把那一句标题吞掉了。
            if (TrySummary(t, out var summary))
            {
                Add(blocks, NotesBlockKind.Heading, 3, summary);
                continue;
            }

            if (IsTag(t, "details")) continue;

            // # 标题（1–6 级都收，界面上只分三档字号）
            if (t[0] == '#')
            {
                var hashes = 0;
                while (hashes < t.Length && t[hashes] == '#') hashes++;
                if (hashes < t.Length && (t[hashes] == ' ' || t[hashes] == '\t'))
                {
                    var level = hashes <= 1 ? 1 : hashes == 2 ? 2 : 3;
                    Add(blocks, NotesBlockKind.Heading, level, t[hashes..].Trim());
                    continue;
                }
            }

            // --- / *** / ___ 分隔线：靠块间距分隔，不需要一根横线
            if (IsRule(t)) continue;

            var indent = IndentWidth(line);
            if (BulletText(t) is { } bullet)
            {
                // 两个空格算一层（制表符按两格算），最多三层
                // （两级缩进就够放下"包里有什么"这种子项）
                var level = Math.Clamp(1 + indent / 2, 1, 3);
                Add(blocks, NotesBlockKind.Bullet, level, bullet);
                continue;
            }

            // > 引用：去掉箭头当普通段落（公告里的引用就是"补充说明"）
            var body = t[0] == '>' ? t[1..].TrimStart() : t;
            if (body.Length == 0) continue;
            Add(blocks, NotesBlockKind.Paragraph, 1, body);
        }

        FlushCode();
        return blocks;
    }

    /// <summary>
    /// 只取**这一版改了什么**（`## 更新内容` 那一节），把发布页上与之无关的段落挡在弹窗外：
    /// 附件列表（`## 下载`）、`&lt;details&gt;` 折叠的首次启动说明、末尾那句「完整变更」链接。
    ///
    /// 为什么要在解析层做：弹窗是"更新说明"，不是发布页的第二份拷贝 —— 附件在关于页已经
    /// 有「下载」按钮，再列一遍只会把真正的改动挤到滚动条下面。
    ///
    /// 三条退路（**宁可多显示，也不许显示成空的**）：
    ///   · 正文没有 `## 更新内容` 这类小标题 ⇒ 整篇照原样返回（老发布/一句话公告）；
    ///   · 那一节只有标题、下面没有正文 ⇒ 整篇返回；
    ///   · 正文里根本没有标题（解析出 0 块）⇒ 空表，由界面写兜底文案。
    /// </summary>
    public static IReadOnlyList<NotesBlock> Content(string? markdown)
    {
        var all = Parse(markdown);
        if (all.Count == 0) return all;

        var start = -1;
        var level = 2;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Kind != NotesBlockKind.Heading) continue;
            if (!IsUpdateHeading(Text(all[i]))) continue;
            start = i + 1;
            level = all[i].Level;
            break;
        }
        if (start < 0) return all;

        // 到下一个同级（或更高级）标题为止：`### 新增` 这些是这一节的内容，不能截断
        var end = all.Count;
        for (var i = start; i < all.Count; i++)
        {
            if (all[i].Kind == NotesBlockKind.Heading && all[i].Level <= level)
            {
                end = i;
                break;
            }
        }
        if (end <= start) return all;

        return all.Skip(start).Take(end - start).ToList();
    }

    /// <summary>`## 更新内容` / `## 更新日志` / `## 更新说明` / `## Release Notes` / `## 变更`。</summary>
    private static bool IsUpdateHeading(string text)
    {
        var t = text.Trim().TrimEnd('：', ':').Trim();
        return t is "更新内容" or "更新日志" or "更新说明" or "Release Notes" or "release notes"
            or "本次更新" or "变更内容" or "更新";
    }

    /// <summary>块里的可见文字（判定小标题用，界面不直接用）。</summary>
    public static string Text(NotesBlock b) => string.Concat(b.Spans.Select(s => s.Text));

    private static void Add(List<NotesBlock> blocks, NotesBlockKind kind, int level, string text)
    {
        var spans = ParseInline(text);
        if (spans.Count == 0) return;      // 只剩标签的行（比如单独一行 <br>）不成块
        blocks.Add(new NotesBlock(kind, level, spans));
    }

    /// <summary>
    /// 行内片段：`**粗体**`、`` `代码` ``、`[文字](地址)`、`&lt;地址&gt;`、裸 http(s) 地址。
    /// 认不出的字符原样留在 Text 片段里。
    /// </summary>
    public static IReadOnlyList<NotesSpan> ParseInline(string? text)
    {
        var spans = new List<NotesSpan>();
        if (string.IsNullOrEmpty(text)) return spans;

        var plain = new System.Text.StringBuilder();

        void Flush()
        {
            if (plain.Length == 0) return;
            spans.Add(new NotesSpan(NotesSpanKind.Text, Decode(plain.ToString())));
            plain.Clear();
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            // ** 粗体
            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    spans.Add(new NotesSpan(NotesSpanKind.Bold,
                        Decode(StripTags(text[(i + 2)..end]).Trim())));
                    i = end + 2;
                    continue;
                }
            }

            // `行内代码`
            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    spans.Add(new NotesSpan(NotesSpanKind.Code, text[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
            }

            // [文字](地址)
            if (c == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close > i + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var end = text.IndexOf(')', close + 2);
                    if (end > close + 2)
                    {
                        var label = Decode(StripTags(text[(i + 1)..close]).Trim());
                        var url = text[(close + 2)..end].Trim();
                        Flush();
                        spans.Add(new NotesSpan(NotesSpanKind.Link,
                            label.Length > 0 ? label : url, IsHttp(url) ? url : null));
                        i = end + 1;
                        continue;
                    }
                }
            }

            // <https://…> 自动链接 / 其它 HTML 标签（<br>、<strong>…）：标签本身丢掉
            if (c == '<')
            {
                var end = text.IndexOf('>', i + 1);
                if (end > i + 1)
                {
                    var inner = text[(i + 1)..end];
                    if (IsHttp(inner))
                    {
                        Flush();
                        spans.Add(new NotesSpan(NotesSpanKind.Link, inner, inner));
                    }
                    i = end + 1;
                    continue;
                }
            }

            // 裸地址（发布正文末尾那句「完整变更：https://…」，不点也能看，但点了更顺）
            if ((c is 'h' or 'H') && (i == 0 || IsUrlBoundary(text[i - 1]))
                && TryBareUrl(text, i, out var len))
            {
                Flush();
                var url = text.Substring(i, len);
                spans.Add(new NotesSpan(NotesSpanKind.Link, url, url));
                i += len;
                continue;
            }

            plain.Append(c);
            i++;
        }

        Flush();
        return spans;
    }

    // ---------------------------------------------------------------- 行级小工具

    /// <summary>行首缩进的"按空格算"宽度：制表符算两格（发布正文里最多用两级缩进）。</summary>
    private static int IndentWidth(string line)
    {
        var w = 0;
        foreach (var c in line)
        {
            if (c == ' ') w++;
            else if (c == '\t') w += 2;
            else break;
        }
        return w;
    }

    /// <summary>`&lt;details…` / `&lt;/details&gt;`。标签后面可能是 `&gt;`，也可能直接接 `&lt;summary&gt;`。</summary>
    private static bool IsTag(string t, string name)
        => t.StartsWith("<" + name, StringComparison.OrdinalIgnoreCase)
           || t.StartsWith("</" + name, StringComparison.OrdinalIgnoreCase);

    /// <summary>取 `&lt;summary&gt;文字&lt;/summary&gt;` 里的文字；不是这一行返回 false。</summary>
    private static bool TrySummary(string t, out string text)
    {
        text = "";
        var open = t.IndexOf("<summary", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return false;

        var start = t.IndexOf('>', open);
        if (start < 0) return false;
        start++;

        var end = t.IndexOf("</summary", start, StringComparison.OrdinalIgnoreCase);
        text = (end > start ? t[start..end] : t[start..]).Trim();
        return true;
    }

    private static bool IsRule(string t)
    {
        if (t.Length < 3) return false;
        var c = t[0];
        if (c is not ('-' or '*' or '_')) return false;
        foreach (var ch in t)
            if (ch != c) return false;
        return true;
    }

    /// <summary>`- 文字` / `* 文字` / `+ 文字` → 文字；不是列表项返回 null。</summary>
    private static string? BulletText(string t)
    {
        if (t.Length < 3) return null;      // 至少 "标记 + 空格 + 一个字"
        if (t[0] is not ('-' or '*' or '+')) return null;
        if (t[1] != ' ' && t[1] != '\t') return null;
        var body = t[2..].Trim();
        return body.Length == 0 ? null : body;
    }

    // ---------------------------------------------------------------- 行内小工具

    private static bool IsHttp(string? s)
        => s is not null
           && (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

    /// <summary>地址前面那一位：只有空格 / 标点才算"独立的一个地址"，避免把 `xhttps://` 也连上。</summary>
    private static bool IsUrlBoundary(char c)
        => !char.IsLetterOrDigit(c) && c != '/' && c != '.' && c != '%';

    private static bool TryBareUrl(string text, int start, out int len)
    {
        len = 0;
        var rest = text.AsSpan(start);
        if (!rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return false;

        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) break;
            if (c is ')' or '>' or '"' or '\'' or ']' or '}' or '|'
                or '，' or '。' or '；' or '、' or '）' or '》' or '”') break;
            i++;
        }
        // 末尾的句点 / 逗号属于句子，不属于地址
        while (i > start && text[i - 1] is '.' or ',' or ':' or ';') i--;
        len = i - start;
        return len > "https://".Length;
    }

    /// <summary>把行内残留的 HTML 标签去掉（`&lt;strong&gt;`、`&lt;br&gt;` 这类来自发布页的富文本）。</summary>
    private static string StripTags(string s)
    {
        if (s.IndexOf('<') < 0) return s;
        var sb = new System.Text.StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '<')
            {
                var end = s.IndexOf('>', i + 1);
                if (end > i + 1) { i = end + 1; continue; }
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>解几个正文里会出现的 HTML 实体（不引 System.Net.WebUtility 的整表：这几样就够）。</summary>
    private static string Decode(string s)
    {
        if (s.IndexOf('&') < 0) return s;
        return s
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&#39;", "'", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&nbsp;", " ", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);   // 最后解，避免把 &amp;lt; 解成 <
    }
}
