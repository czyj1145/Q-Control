using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace QControl.Hal.Sys;

/// <summary>
/// 把本机的 ACPI 固件表（DSDT / SSDT）导出成 `.aml` 文件。
///
/// <para>
/// 为什么需要它：判断一台机器**到底有几档显卡模式**，证据在固件里 ——
/// DSDT 里处理 WMI 0x0203 的那段按哪几个值分支（本机是 1/2/3 三个），
/// 而不是 EC 读回来的当前值。给别的模具补档案时同理：一份 DSDT 比十轮采集更能说清 EC 命令结构。
/// </para>
/// <para>
/// ⚠️ **只读**；导出的文件带机器信息（OEM 串、UUID 之类），只落本机 logs，
/// 不进「机型适配报告」、不上传。
/// </para>
/// <para>
/// ⚠️ **为什么不用 GetSystemFirmwareTable**：Windows Vista 之后这个 API 对 ACPI 提供者
/// 只回一张 276 字节的 FACP（实测：本机以管理员身份跑也只拿到那 276 字节，里面没有 DSDT），
/// 拿它当"读不到"会误判。真正可用的路是注册表 ——
/// <c>HKLM\HARDWARE\ACPI\{DSDT,SSDT}\&lt;OEMID&gt;\&lt;TableID&gt;\&lt;Rev&gt;</c> 下的
/// `00000000` 值就是**整张表的原始字节**（本机 DSDT 573,708 字节、SSDT 13,085 字节，头四字节就是 "DSDT"/"SSDT"），
/// 普通用户可读，不需要驱动、不需要管理员。
/// </para>
/// </summary>
public static class AcpiTables
{
    /// <summary>注册表里表体的值名（Windows 只放这一份）。</summary>
    private const string BodyValue = "00000000";

    private static readonly string[] Kinds = ["DSDT", "SSDT"];

    /// <summary>
    /// 导出到 <paramref name="dir"/>（不存在就建）。返回给界面/接口看的结果对象。
    /// **同步且很快**（读注册表里的几块内存，几毫秒）。
    /// </summary>
    public static JsonObject Dump(string dir)
    {
        var result = new JsonObject { ["ok"] = false, ["dir"] = dir };
        var tables = new JsonArray();
        var hasDsdt = false;

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception e)
        {
            result["error"] = "建目录失败：" + e.Message;
            return result;
        }

        var failed = new List<string>();

        foreach (var kind in Kinds)
        {
            using var root = Registry.LocalMachine.OpenSubKey($@"HARDWARE\ACPI\{kind}");
            if (root is null) continue;

            foreach (var oem in root.GetSubKeyNames())
            {
                using var oemKey = root.OpenSubKey(oem);
                if (oemKey is null) continue;

                foreach (var table in oemKey.GetSubKeyNames())
                {
                    using var tableKey = oemKey.OpenSubKey(table);
                    if (tableKey is null) continue;

                    foreach (var rev in tableKey.GetSubKeyNames())
                    {
                        using var revKey = tableKey.OpenSubKey(rev);
                        var blob = revKey?.GetValue(BodyValue) as byte[];
                        // 空值 / 非字节数组：这一条跳过（注册表被裁剪过的机器上很常见）
                        if (blob is null || blob.Length < 36) continue;

                        // 签名以表体为准（键名是 Windows 从表头抄的，个别机器上会不一致）
                        var sig = Encoding.ASCII.GetString(blob, 0, 4);
                        sig = new string(sig.Where(char.IsLetterOrDigit).ToArray());
                        if (sig.Length != 4) sig = kind;

                        var file = Path.Combine(dir,
                            $"{sig}-{Clean(oem)}-{Clean(table)}-{Clean(rev)}.aml");
                        try
                        {
                            File.WriteAllBytes(file, blob);
                        }
                        catch (Exception e)
                        {
                            failed.Add($"{sig}: {e.Message}");
                            continue;
                        }

                        tables.Add(new JsonObject
                        {
                            ["sig"] = sig,
                            ["len"] = blob.Length,
                            ["file"] = Path.GetFileName(file),
                        });
                        if (sig == "DSDT") hasDsdt = true;
                    }
                }
            }
        }

        result["tables"] = tables;
        result["has_dsdt"] = hasDsdt;

        if (!hasDsdt)
        {
            result["error"] = "注册表里没有 DSDT 表体（HKLM\\HARDWARE\\ACPI\\DSDT\\*\\*\\*\\00000000）";
            return result;
        }

        if (failed.Count > 0)
        {
            // 部分成功也要说清：这一次拿到几张、哪几张没写进去
            result["error"] = "有表没写进磁盘：" + string.Join("；", failed.Take(5));
        }

        result["ok"] = true;
        return result;
    }

    /// <summary>OEM ID / 表名里有空格和括号，落盘前清成安全字符。</summary>
    private static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.ToString().Trim('_') is { Length: > 0 } t ? t : "_";
    }
}
