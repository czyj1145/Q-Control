using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 发布公告的解析（`ReleaseNotes`）。
///
/// 这份东西有两个真实现场：GitHub / Gitee 的 release body 是**手写 Markdown**，
/// 版式随时可能多一点标记；而解析器跑在「更新说明」弹窗里 —— 它抛一次异常，
/// 用户就永远看不到这一版改了什么。所以这里的用例都钉在"认不出的东西不许丢字"上。
/// </summary>
public class ReleaseNotesTests
{
    private static string Text(NotesBlock b) => string.Concat(b.Spans.Select(s => s.Text));

    private static IReadOnlyList<NotesBlock> Parse(string md) => ReleaseNotes.Parse(md);

    // ---- 空与边界 ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n\t\n")]
    public void 空正文解析成空表(string? md)
        => Assert.Empty(Parse(md!));

    [Fact]
    public void 只有标签的行不成块()
    {
        Assert.Empty(Parse("<details>\n</details>\n<br>\n---"));
    }

    // ---- 线上那份正文的真实版式 ----

    private const string RealBody = """
## 更新内容
### 新增
**侧栏红点.** 检测到新版本时，侧栏「关于」上挂一颗点。
### 修复
**关于页.** 长句不再折成两行。

## 下载
- **Windows 安装版** — [QControl-0.2.0-setup-win-x64.exe](https://example.com/setup.exe)（推荐）
**Windows 绿色版** — [QControl-0.2.0-portable-win-x64.zip](https://example.com/portable.zip)（免安装）

<details><summary><strong>首次启动与其他说明</strong></summary>
### 首次启动
第一次打开会请求一次管理员权限。
</details>

**完整变更**：https://example.com/compare/v0.1.0...v0.2.0
""";

    [Fact]
    public void 线上版式逐块认下来()
    {
        var blocks = Parse(RealBody);

        Assert.Equal(
        [
            (NotesBlockKind.Heading, 2, "更新内容"),
            (NotesBlockKind.Heading, 3, "新增"),
            (NotesBlockKind.Paragraph, 1, "侧栏红点. 检测到新版本时，侧栏「关于」上挂一颗点。"),
            (NotesBlockKind.Heading, 3, "修复"),
            (NotesBlockKind.Paragraph, 1, "关于页. 长句不再折成两行。"),
            (NotesBlockKind.Heading, 2, "下载"),
            (NotesBlockKind.Bullet, 1, "Windows 安装版 — QControl-0.2.0-setup-win-x64.exe（推荐）"),
            (NotesBlockKind.Paragraph, 1, "Windows 绿色版 — QControl-0.2.0-portable-win-x64.zip（免安装）"),
            (NotesBlockKind.Heading, 3, "首次启动与其他说明"),
            (NotesBlockKind.Heading, 3, "首次启动"),
            (NotesBlockKind.Paragraph, 1, "第一次打开会请求一次管理员权限。"),
            (NotesBlockKind.Paragraph, 1, "完整变更：https://example.com/compare/v0.1.0...v0.2.0"),
        ],
            blocks.Select(b => (b.Kind, b.Level, Text(b))).ToList());
    }

    [Fact]
    public void 加粗与链接各自成片段()
    {
        var bullet = Parse("- **Windows 安装版** — [setup.exe](https://example.com/setup.exe)（推荐）")[0];

        Assert.Collection(bullet.Spans,
            s => { Assert.Equal(NotesSpanKind.Bold, s.Kind); Assert.Equal("Windows 安装版", s.Text); },
            s => { Assert.Equal(NotesSpanKind.Text, s.Kind); Assert.Equal(" — ", s.Text); },
            s =>
            {
                Assert.Equal(NotesSpanKind.Link, s.Kind);
                Assert.Equal("setup.exe", s.Text);
                Assert.Equal("https://example.com/setup.exe", s.Url);
            },
            s => { Assert.Equal(NotesSpanKind.Text, s.Kind); Assert.Equal("（推荐）", s.Text); });
    }

    [Fact]
    public void 完整变更那行的地址是可点的链接()
    {
        var line = Parse("**完整变更**：https://example.com/compare/v0.1.0...v0.2.0").Single();
        var link = line.Spans.Single(s => s.Kind == NotesSpanKind.Link);

        Assert.Equal("https://example.com/compare/v0.1.0...v0.2.0", link.Url);
    }

    // ---- 缩进 / 有序 / 引用 ----

    [Theory]
    [InlineData("- 一级", 1)]
    [InlineData("  - 两级", 2)]
    [InlineData("    * 三级", 3)]
    [InlineData("\t- 两级", 2)]
    public void 列表项的缩进层级(string line, int level)
    {
        var b = Parse(line).Single();
        Assert.Equal(NotesBlockKind.Bullet, b.Kind);
        Assert.Equal(level, b.Level);
    }

    [Fact]
    public void 有序列表当段落_序号原样留着()
    {
        var b = Parse("1. 先关掉原厂控制中心").Single();
        Assert.Equal(NotesBlockKind.Paragraph, b.Kind);
        Assert.Equal("1. 先关掉原厂控制中心", Text(b));
    }

    [Fact]
    public void 引用去掉箭头当段落()
    {
        var b = Parse("> 只影响这一版").Single();
        Assert.Equal(NotesBlockKind.Paragraph, b.Kind);
        Assert.Equal("只影响这一版", Text(b));
    }

    // ---- 代码围栏 ----

    [Fact]
    public void 围栏内的内容原样保留_围栏行不上屏()
    {
        var blocks = Parse("```\nqcontrol --selftest\n  --page about\n```");
        var code = blocks.Single();

        Assert.Equal(NotesBlockKind.Code, code.Kind);
        Assert.Equal("qcontrol --selftest\n  --page about", Text(code));
    }

    [Fact]
    public void 围栏里的星号不当加粗()
    {
        var code = Parse("```\n** 不是加粗 **\n```").Single();
        Assert.Equal(NotesSpanKind.Code, code.Spans.Single().Kind);
        Assert.Equal("** 不是加粗 **", Text(code));
    }

    // ---- HTML 残留 ----

    [Fact]
    public void 实体与内联标签都解掉()
    {
        var b = Parse("Fan &lt; 30% &amp; **<strong>静音</strong>**").Single();

        Assert.Equal("Fan < 30% & 静音", Text(b));
        Assert.Contains(b.Spans, s => s.Kind == NotesSpanKind.Bold && s.Text == "静音");
    }

    [Fact]
    public void 尖括号里的非地址不当链接()
    {
        var b = Parse("温度 <sub>CPU</sub> 与 5&lt;6").Single();
        Assert.Equal("温度 CPU 与 5<6", Text(b));
        Assert.DoesNotContain(b.Spans, s => s.Kind == NotesSpanKind.Link);
    }

    // ---- Content：弹窗只画「更新内容」那一节 ----

    [Fact]
    public void 只取更新内容那一节_附件与完整变更不进弹窗()
    {
        var blocks = ReleaseNotes.Content(RealBody);

        Assert.Equal(
        [
            (NotesBlockKind.Heading, 3, "新增"),
            (NotesBlockKind.Paragraph, 1, "侧栏红点. 检测到新版本时，侧栏「关于」上挂一颗点。"),
            (NotesBlockKind.Heading, 3, "修复"),
            (NotesBlockKind.Paragraph, 1, "关于页. 长句不再折成两行。"),
        ],
            blocks.Select(b => (b.Kind, b.Level, Text(b))).ToList());
    }

    [Fact]
    public void 没有更新内容小标题时整篇照原样()
    {
        const string md = "关于页可以在控制中心内下载并安装新版本；曲线接管更稳。\n\n- 顺手修了一处";
        Assert.Equal(ReleaseNotes.Parse(md).Count, ReleaseNotes.Content(md).Count);
    }

    [Fact]
    public void 只有标题没有正文时退回整篇()
    {
        // `## 更新内容` 下面直接就是 `## 下载`：这一节等于空的，不能因此把整篇吞掉
        const string md = "## 更新内容\n\n## 下载\n- setup.exe";
        var blocks = ReleaseNotes.Content(md);

        Assert.NotEmpty(blocks);
        Assert.Contains(blocks, b => Text(b) == "下载");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n")]
    public void 空正文取不到任何一节(string? md) => Assert.Empty(ReleaseNotes.Content(md));

    [Fact]
    public void 三级小标题算这一节的内容_下一个二级标题才收住()
    {
        const string md = "## 更新内容\n改了 A。\n### 修复\n改了 B。\n## 其他\n不该出现。";
        var blocks = ReleaseNotes.Content(md);

        Assert.Equal(["改了 A。", "修复", "改了 B。"], blocks.Select(Text).ToList());
    }

    // ---- 不抛异常（正文来自网络）----

    [Theory]
    [InlineData("###")]
    [InlineData("**")]
    [InlineData("[文字](")]
    [InlineData("<")]
    [InlineData("<summary>没闭合")]
    [InlineData("https://")]
    [InlineData("- ")]
    [InlineData("---   ")]
    [InlineData("​零宽字符​")]
    public void 残破的行也不许抛(string md)
    {
        var ex = Record.Exception(() => ReleaseNotes.Parse(md));
        Assert.Null(ex);
    }

    [Fact]
    public void 非http的链接只留文字()
    {
        var b = Parse("[点这里](javascript:alert(1))").Single();
        var link = b.Spans.First(s => s.Kind == NotesSpanKind.Link);

        Assert.Equal("点这里", link.Text);
        Assert.Null(link.Url);
    }
}
