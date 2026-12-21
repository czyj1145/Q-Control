using System.Text;
using Microsoft.Win32;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// 事务开始前的"非文件侧"快照：卸载项的全部值 + 四个启动入口快捷方式。
///
/// 为什么要一起快照：覆盖安装失败时只把 dll 换回去还不够 —— 用户看到的版本来自卸载项，
/// 双击启动走的是快捷方式。版本登记写成新版、exe 却退回旧版，或者反过来，都是
/// "旧版文件、版本登记和启动入口不一致"的混装。两者必须在同一个事务里一起恢复。
/// </summary>
internal static class InstallSnapshot
{
    private static string[] ShortcutPaths(SetupOptions o) =>
    [
        Path.Combine(o.ProgramMenuDir, SetupOptions.ShortcutName + ".lnk"),
        Path.Combine(o.ProgramMenuDir, SetupOptions.UninstallLinkName + ".lnk"),
        Path.Combine(o.InstallDir, SetupOptions.UninstallLinkName + ".lnk"),
        Path.Combine(o.DesktopDir, SetupOptions.ShortcutName + ".lnk"),
    ];

    private static string SnapshotDir(TransactionInfo info) => Path.Combine(info.Dir, "snapshot");

    /// <summary>在动第一刀之前调用；快照写不进去就中止安装，而不是带着不完整快照往下走。</summary>
    public static void Capture(SetupOptions o, InstallTransaction txn)
    {
        var dir = Path.Combine(txn.Info.Dir, "snapshot");
        Directory.CreateDirectory(dir);

        var registry = new List<string>();
        try
        {
            using var key = o.UninstallRootKey.OpenSubKey(o.UninstallKeyPath);
            if (key is null)
            {
                registry.Add("key=absent");
            }
            else
            {
                registry.Add("key=present");
                foreach (var name in key.GetValueNames())
                {
                    var kind = key.GetValueKind(name);
                    var bytes = Encode(key.GetValue(name), kind);
                    registry.Add("value\t" + Enc(name) + "\t" + (int)kind + "\t" + Convert.ToBase64String(bytes));
                }
            }
        }
        catch (Exception ex)
        {
            throw new SetupException(UiLoc.T("读旧版本登记失败（不敢在没有快照的情况下覆盖）：") + ex.Message);
        }
        File.WriteAllLines(Path.Combine(dir, "registry.txt"), registry, Encoding.UTF8);

        var links = new List<string>();
        var paths = ShortcutPaths(o);
        for (var i = 0; i < paths.Length; i++)
        {
            var backupName = "s" + i + ".lnk";
            var existed = File.Exists(paths[i]);
            if (existed) File.Copy(paths[i], Path.Combine(dir, backupName), overwrite: true);
            links.Add(Enc(paths[i]) + "\t" + (existed ? "1" : "0") + "\t" + backupName);
        }
        File.WriteAllLines(Path.Combine(dir, "shortcuts.txt"), links, Encoding.UTF8);
    }

    /// <summary>恢复快照。没有快照文件（Capture 失败/进程刚起来）就什么都不做。</summary>
    public static void Restore(SetupOptions o, TransactionInfo info)
    {
        var dir = SnapshotDir(info);
        RestoreRegistry(o, Path.Combine(dir, "registry.txt"));
        RestoreShortcuts(Path.Combine(dir, "shortcuts.txt"), dir);
    }

    private static void RestoreRegistry(SetupOptions o, string path)
    {
        if (!File.Exists(path)) return;
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("读版本登记快照失败：") + ex.Message);
            return;
        }

        try
        {
            if (lines.Contains("key=absent"))
            {
                o.UninstallRootKey.DeleteSubKeyTree(o.UninstallKeyPath, throwOnMissingSubKey: false);
                return;
            }

            var saved = new Dictionary<string, (RegistryValueKind Kind, byte[] Data)>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines)
            {
                var p = line.Split('\t');
                if (p.Length != 4 || p[0] != "value") continue;
                saved[Dec(p[1])] = ((RegistryValueKind)int.Parse(p[2]), Convert.FromBase64String(p[3]));
            }

            using var key = o.UninstallRootKey.CreateSubKey(o.UninstallKeyPath, writable: true)
                ?? throw new SetupException(UiLoc.T("恢复版本登记失败（打不开注册表键）"));
            foreach (var name in key.GetValueNames())
                if (!saved.ContainsKey(name)) key.DeleteValue(name, throwOnMissingValue: false);
            foreach (var pair in saved)
                key.SetValue(pair.Key, Decode(pair.Value.Data, pair.Value.Kind), pair.Value.Kind);
            Log.Info(UiLoc.T("旧版本登记已恢复：") + o.UninstallKeyPath);
        }
        catch (Exception ex)
        {
            throw new SetupException(UiLoc.T("恢复旧版本登记失败：") + ex.Message);
        }
    }

    private static void RestoreShortcuts(string manifest, string dir)
    {
        if (!File.Exists(manifest)) return;
        string[] lines;
        try { lines = File.ReadAllLines(manifest, Encoding.UTF8); }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("读快捷方式快照失败：") + ex.Message);
            return;
        }

        foreach (var line in lines)
        {
            var p = line.Split('\t');
            if (p.Length != 3) continue;
            var target = Dec(p[0]);
            var backup = Path.Combine(dir, p[2]);
            try
            {
                if (p[1] == "1")
                {
                    if (!File.Exists(backup)) continue;
                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(backup, target, overwrite: true);
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(UiLoc.T($"恢复快捷方式失败（{target}）：{ex.Message}"));
            }
        }
    }

    private static byte[] Encode(object? value, RegistryValueKind kind)
    {
        if (value is null) return [];
        return value switch
        {
            string s => Encoding.UTF8.GetBytes(s),
            int i => BitConverter.GetBytes(i),
            long l => BitConverter.GetBytes(l),
            byte[] b => b,
            string[] arr => Encoding.UTF8.GetBytes(string.Join("\n", arr)),
            _ => Encoding.UTF8.GetBytes(value.ToString() ?? ""),
        };
    }

    private static object Decode(byte[] data, RegistryValueKind kind)
        => kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => Encoding.UTF8.GetString(data),
            RegistryValueKind.DWord when data.Length >= 4 => BitConverter.ToInt32(data, 0),
            RegistryValueKind.QWord when data.Length >= 8 => BitConverter.ToInt64(data, 0),
            RegistryValueKind.Binary => data,
            RegistryValueKind.MultiString => Encoding.UTF8.GetString(data).Split('\n'),
            _ => Encoding.UTF8.GetString(data),
        };

    private static string Enc(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));

    private static string Dec(string text)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
        catch { return ""; }
    }
}
