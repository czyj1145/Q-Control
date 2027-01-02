using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace QControl.Shared;

/// <summary>安装状态文件的读取结果。</summary>
public sealed class InstallStatusSnapshot
{
    public int Pid { get; set; }
    public int Stage { get; set; }
    public string? Text { get; set; }
    public string Version { get; set; } = "";
    public DateTime Started { get; set; }
    public DateTime Updated { get; set; }
    public bool Done { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// 安装器在 `/silent` 覆盖安装期间写、主程序读的“正在做到哪一步”状态文件
/// （`ProgramData\Q-Control\update\install-status.txt`）。
///
/// 为什么要有：`/silent` 没有窗口、没有进度回调给界面，主程序界面只能干等；
/// 一旦安装器卡住或失败，界面既不知道停在哪一步，也没有恢复按钮的依据。
/// 安装器每一步都写这里，界面轮询主程序就能显示真实步骤与已用时；
/// 失败或安装器意外退出时主程序据此把界面恢复到可重试状态。
///
/// ⚠️ 与 <see cref="UpdateHandoff"/> 同目录、同风格（key=value 纯文本，net48 与 net10 共用，
///    不带 JSON 依赖）；值里的换行转义成 `\n` 一行一个字段。
/// </summary>
public static class InstallStatus
{
    private static readonly object Gate = new();
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);
    private static DateTime _lastWrite = DateTime.MinValue;
    private static int _lastStage = -1;
    private static string? _lastText;
    private static DateTime _started = DateTime.MinValue;
    private static int _pid;
    private static string _version = "";

    public static string FilePath => Path.Combine(UpdateHandoff.DirectoryPath, "install-status.txt");

    /// <summary>一次静默安装开始（安装器入口调用）。</summary>
    public static void Start(int pid, string version, string text)
    {
        lock (Gate)
        {
            _pid = pid;
            _version = version ?? "";
            _started = DateTime.Now;
            _lastWrite = DateTime.MinValue;
            _lastStage = -1;
            _lastText = null;
            WriteLocked(0, text, done: false, ok: false, error: null);
        }
    }

    /// <summary>安装进度回调：把当前步骤写进状态文件（200ms 内同一步骤不重复写）。</summary>
    public static void Step(int stage, string text)
    {
        lock (Gate)
        {
            if (_started == DateTime.MinValue) return;
            var now = DateTime.Now;
            if (stage == _lastStage && text == _lastText && now - _lastWrite < TimeSpan.FromMilliseconds(200))
                return;
            WriteLocked(stage, text, done: false, ok: false, error: null);
        }
    }

    /// <summary>安装结束（成功或失败）。安装器退出前调用。</summary>
    public static void Finish(bool ok, string text, string? error)
    {
        lock (Gate)
        {
            if (_started == DateTime.MinValue)
            {
                _started = DateTime.Now;
                _pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            WriteLocked(ok ? 100 : _lastStage < 0 ? 0 : _lastStage, text, done: true, ok: ok, error: error);
        }
    }

    /// <summary>删掉旧状态（主程序起新一次安装前调用，避免上一次的失败结果误判本次）。</summary>
    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch
        {
            // 删不掉不影响安装，下一次 Start 会覆盖
        }
    }

    /// <summary>读状态文件；不存在 / 读不了 / 超过 2 小时一律返回 null。</summary>
    public static InstallStatusSnapshot? Read()
    {
        string[] lines;
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return null;
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch
        {
            return null;
        }

        var s = new InstallStatusSnapshot();
        var seen = false;
        foreach (var line in lines)
        {
            var i = line.IndexOf('=');
            if (i <= 0) continue;
            var key = line.Substring(0, i).Trim();
            var value = Unescape(line.Substring(i + 1).Trim());
            switch (key)
            {
                case "pid":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                        s.Pid = pid;
                    seen = true;
                    break;
                case "stage":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stage))
                        s.Stage = stage;
                    seen = true;
                    break;
                case "text":
                    s.Text = value;
                    seen = true;
                    break;
                case "version":
                    s.Version = value;
                    break;
                case "started":
                    s.Started = ParseTime(value);
                    break;
                case "updated":
                    s.Updated = ParseTime(value);
                    break;
                case "done":
                    s.Done = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                    seen = true;
                    break;
                case "ok":
                    s.Ok = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                    break;
                case "error":
                    s.Error = value.Length == 0 ? null : value;
                    break;
            }
        }

        if (!seen) return null;
        var at = s.Updated == DateTime.MinValue ? s.Started : s.Updated;
        if (at == DateTime.MinValue || DateTime.Now - at > MaxAge) return null;
        return s;
    }

    private static void WriteLocked(int stage, string text, bool done, bool ok, string? error)
    {
        try
        {
            var now = DateTime.Now;
            if (_started == DateTime.MinValue) _started = now;
            Directory.CreateDirectory(UpdateHandoff.DirectoryPath);
            var pid = _pid > 0 ? _pid : System.Diagnostics.Process.GetCurrentProcess().Id;
            var lines = new[]
            {
                "pid=" + pid.ToString(CultureInfo.InvariantCulture),
                "stage=" + stage.ToString(CultureInfo.InvariantCulture),
                "text=" + Escape(text ?? ""),
                "version=" + Escape(_version),
                "started=" + _started.ToString("o", CultureInfo.InvariantCulture),
                "updated=" + now.ToString("o", CultureInfo.InvariantCulture),
                "done=" + (done ? "true" : "false"),
                "ok=" + (ok ? "true" : "false"),
                "error=" + Escape(error ?? ""),
            };
            // 先写临时文件再整份替换：主程序每 500ms 读一次，直接覆盖会读到写了一半的
            // 空文件（步骤闪空、甚至被当成“没有状态”）。替换失败（被杀软或读者占用）才退回直接写。
            var path = FilePath;
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllLines(tmp, lines, Encoding.UTF8);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.WriteAllLines(path, lines, Encoding.UTF8);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 临时文件清不掉不影响 */ }
            }
            _lastWrite = now;
            _lastStage = stage;
            _lastText = text;
        }
        catch
        {
            // 状态文件写不进去不该影响安装本身
        }
    }

    private static DateTime ParseTime(string s)
        => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t
            : DateTime.MinValue;

    private static string Escape(string value)
        => value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n");

    private static string Unescape(string value)
        => value.Replace("\\n", "\n");
}
