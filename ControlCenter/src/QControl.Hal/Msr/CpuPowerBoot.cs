using System.IO;
using System.Text.Json.Nodes;

namespace QControl.Hal.Msr;

/// <summary>
/// 把功耗墙与四路电压偏移**记下来并在开机 / 唤醒时重放**。
///
/// 为什么必须重放：MSR 是易失的 —— 重启、睡眠、休眠之后 PL1/PL2 与 FIVR 偏移都会回到
/// 固件默认。不重放的话，用户设的「狂暴 110W / 欠压 -150」过一夜就没了，而界面上还显示着
/// 他设的值（那正是本项目最忌讳的"界面在骗人"）。
///
/// 为什么不写注册表/计划任务：一个 JSON 就够（值小、写得少、人看得懂），
/// 路径在 `ProgramData\Q-Control\cpu-power.json`，与采集包放在一起，卸载时一起走。
///
/// 通道：<see cref="MsrAccess"/>（PawnIO）。**启动服务是允许的，创建服务绝对不行** ——
/// 自己造孤儿服务会让 ACPI 句柄变空指针（项目里有过 0x50 蓝屏的教训）。
/// </summary>
public static class CpuPowerBoot
{
    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Q-Control", "cpu-power.json");

    /// <summary>确保通道就绪：先看模块能不能装，不行就启动已存在的 PawnIO 服务再试。</summary>
    public static bool EnsureDriver() => MsrAccess.EnsureDriver();

    /// <summary>上次由 Q-Control 写入的功耗墙（null = 从没设过）。</summary>
    public static (int Pl1, int Pl2)? Load()
    {
        var n = ReadStore();
        var a = n?["pl1_w"]?.GetValue<int>();
        var b = n?["pl2_w"]?.GetValue<int>();
        return a is { } x && b is { } y ? (x, y) : null;
    }

    /// <summary>上次由 Q-Control 写入的六路电压偏移（某一路没写过就是 null）。</summary>
    public static (int? Core, int? Cache, int? Gt, int? GtUnslice, int? Sa, int? ECache) LoadVoltages()
    {
        var n = ReadStore();
        return (Num(n, "core_mv"), Num(n, "cache_mv"), Num(n, "gt_mv"),
                Num(n, "gt_unslice_mv"), Num(n, "sa_mv"), Num(n, "e_cache_mv"));
    }

    private static int? Num(JsonNode? n, string key)
    {
        try
        {
            return n?[key] is { } v ? v.GetValue<int>() : null;
        }
        catch
        {
            return null;        // 手改过 / 类型不对：当作没设过，不要因此让开机重放整个失败
        }
    }

    private static JsonObject? ReadStore()
    {
        try
        {
            if (!File.Exists(StorePath)) return null;
            return JsonNode.Parse(File.ReadAllText(StorePath)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 记住这次写入的功耗墙。**与电压共用同一个文件**，所以按"读-改-写"合并，
    /// 不能整个覆盖 —— 覆盖会把上次记的电压抹掉，开机就只剩 PL 被重放。
    /// </summary>
    public static void Save(int pl1Watts, int pl2Watts)
    {
        var n = ReadStore() ?? new JsonObject();
        n["pl1_w"] = pl1Watts;
        n["pl2_w"] = pl2Watts;
        WriteStore(n);
    }

    /// <summary>记住这次写入的电压偏移（只覆盖传了值的那几路）。</summary>
    public static void SaveVoltages(int? core, int? cache, int? gt, int? gtUnslice, int? sa, int? eCache)
    {
        var n = ReadStore() ?? new JsonObject();
        if (core is { } c) n["core_mv"] = c;
        if (cache is { } a) n["cache_mv"] = a;
        if (gt is { } g) n["gt_mv"] = g;
        if (gtUnslice is { } u) n["gt_unslice_mv"] = u;
        if (sa is { } s) n["sa_mv"] = s;
        if (eCache is { } e) n["e_cache_mv"] = e;
        WriteStore(n);
    }

    private static void WriteStore(JsonObject n)
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath)!;
            Directory.CreateDirectory(dir);
            n["saved_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            File.WriteAllText(StorePath, n.ToJsonString());
        }
        catch
        {
            // 存不上不影响功能本身，下次开机不重放而已
        }
    }

    /// <summary>
    /// 重放：确保通道 → 写回上次的功耗墙与四路电压。**失败静默**
    /// （没装 PawnIO / 模块被更新 / MSR 被锁都属正常，界面自己会隐藏）。
    ///
    /// 调用点有两个：① 开机；② 采样线程发现墙钟出现长空档（睡眠/休眠唤醒，见
    /// <c>AppState.WatchWakeGap</c>）。只补 PL 不补电压的话，用户会看到"睡醒之后温度上去了
    /// 但界面还显示着上次设的 -150"。
    /// </summary>
    public static (bool DriverReady, bool Applied) ApplySaved()
    {
        var pl = Load();
        var volt = LoadVoltages();
        if (pl is null && volt is (null, null, null, null, null, null)) return (false, false);

        if (!EnsureDriver()) return (false, false);

        var applied = false;

        if (pl is { } v && PkgPowerLimitMsr.Write(v.Pl1, v.Pl2).Ok) applied = true;

        foreach (var (plane, mv) in new[]
                 {
                     (FivrPlane.Core, volt.Core),
                     (FivrPlane.Cache, volt.Cache),
                     (FivrPlane.Gt, volt.Gt),
                     (FivrPlane.GtUnslice, volt.GtUnslice),
                     (FivrPlane.Sa, volt.Sa),
                     (FivrPlane.ECache, volt.ECache),
                 })
        {
            if (mv is not { } m) continue;
            if (FivrOffset.Write(plane, m).Ok) applied = true;
        }

        return (true, applied);
    }
}
