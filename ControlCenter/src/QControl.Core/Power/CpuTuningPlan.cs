namespace QControl.Core.Power;

/// <summary>套用当前所选 CPU 配置的入口。开机、唤醒、切换配置、采样兜底共用同一条串行路径。</summary>
public enum CpuTuningTrigger
{
    /// <summary>进程启动后的首次套用。</summary>
    Boot,

    /// <summary>墙钟出现长空档（睡眠 / 休眠唤醒）后的强制重放。</summary>
    Wake,

    /// <summary>界面里改了当前选中的配置。</summary>
    Switch,

    /// <summary>打开 CPU 配置总开关。</summary>
    Enable,

    /// <summary>采样拍的兜底套用（选中项没变就不写）。</summary>
    Tick,
}

/// <summary>FIVR 六路电压域。与 Hal 的 FivrPlane 一一对应，Core 侧不依赖平台程序集。</summary>
public enum CpuVoltagePlane
{
    Core,
    Cache,
    Gt,
    GtUnslice,
    Sa,
    ECache,
}

/// <summary>一路真正要写进 MSR 的欠压值（负值；0 不会进这里）。</summary>
public readonly record struct CpuVoltageWrite(CpuVoltagePlane Plane, int MilliVolts);

/// <summary>
/// 一次套用的全部写入计划：两条墙 + 需要写的电压域 + 明确「不偏移」的域。
///
/// 「不偏移」（配置里的 0）不是「把偏移写成 0」，而是**这一路一个字节都不发**。
/// 计划里把它单独记在 <see cref="ZeroPlanes"/>：写入侧据此跳过，旧日志同步侧据此把
/// 这一路记成 0（再次重放时同样跳过），两级都不会把 BIOS / XTU / TS 设的偏移抹掉。
/// </summary>
public sealed record CpuTuningPlan(
    bool IsAmd,
    int? Pl1W,
    int? Pl2W,
    IReadOnlyList<CpuVoltageWrite> Voltages,
    IReadOnlyList<CpuVoltagePlane> ZeroPlanes,
    AmdCpuProfile? Amd = null,
    bool ReleaseAmdOverrides = false)
{
    /// <summary>什么都没配 / 总开关关着 ⇒ 空计划，一个字节都不写。</summary>
    public static readonly CpuTuningPlan Empty =
        new(false, null, null, [], [], null, false);

    /// <summary>这一趟有没有实际写入。AMD 的「交回固件默认」也算一次写入。</summary>
    public bool HasWrites
        => ReleaseAmdOverrides || Amd is not null
           || (Pl1W is not null && Pl2W is not null)
           || Voltages.Count > 0;

    /// <summary>
    /// 是否要调用写入通道。false 时一个字节都不该发，但仍要走 <c>RecordReplay</c>
    /// 把「不偏移」的域同步回旧日志，否则老重放路径会把旧欠压写回来（也不该报「没有可写入的项」）。
    /// </summary>
    public bool NeedsMsrWrite => HasWrites;

    /// <summary>实际写进某一路的 mV；「不偏移」/ 没配过都返回 null（调用方跳过）。</summary>
    public int? Mv(CpuVoltagePlane plane)
    {
        foreach (var w in Voltages)
            if (w.Plane == plane) return w.MilliVolts;
        return null;
    }

    /// <summary>
    /// 旧日志同步时要记下的值：写了的记实际值，「不偏移」记 0，没配过返回 null（保持原记录）。
    /// </summary>
    public int? RecordMv(CpuVoltagePlane plane)
    {
        if (Mv(plane) is { } written) return written;
        foreach (var z in ZeroPlanes)
            if (z == plane) return 0;
        return null;
    }

    /// <summary>
    /// 由配置生成计划。墙必须成对写（只存了一头时另一头会被补齐成不合法的一对）；
    /// 零值按「不偏移」处理，不生成写入。
    /// </summary>
    public static CpuTuningPlan Build(CpuProfile? intel, AmdCpuProfile? amd, bool isAmd, bool enabled)
    {
        if (!enabled) return Empty;

        if (isAmd)
            return amd is null
                ? new CpuTuningPlan(true, null, null, [], [], null, ReleaseAmdOverrides: true)
                : new CpuTuningPlan(true, null, null, [], [], amd);

        if (intel is null) return Empty;

        var wallsComplete = intel.Pl1W is not null && intel.Pl2W is not null;
        var voltages = new List<CpuVoltageWrite>();
        var zeros = new List<CpuVoltagePlane>();

        void Add(CpuVoltagePlane plane, int? mv)
        {
            if (mv is not { } want) return;
            if (CpuVoltageLimit.ResolveWrite(want) is { } target)
                voltages.Add(new CpuVoltageWrite(plane, target));
            else
                zeros.Add(plane);
        }

        Add(CpuVoltagePlane.Core, intel.CoreMv);
        Add(CpuVoltagePlane.Cache, intel.CacheMv);
        Add(CpuVoltagePlane.Gt, intel.GtMv);
        Add(CpuVoltagePlane.GtUnslice, intel.GtUnsliceMv);
        Add(CpuVoltagePlane.Sa, intel.SaMv);
        Add(CpuVoltagePlane.ECache, intel.ECacheMv);

        return new CpuTuningPlan(
            false,
            wallsComplete ? intel.Pl1W : null,
            wallsComplete ? intel.Pl2W : null,
            voltages,
            zeros);
    }

    /// <summary>
    /// 这一套该用什么配置：优先它自己存的值；只有**三套都没存过**时才回退老日志。
    /// 有一套存过却切到另一套没存过的，应当跟随固件，不能把当前套同步进旧日志的值串过去。
    /// </summary>
    public static CpuProfile? ForConfig(CpuProfile? stored, bool anyStored, CpuPowerValues legacy)
        => stored ?? (anyStored ? null : FromLegacy(legacy));

    /// <summary>
    /// 老版本 `cpu-power.json` 里已确认的值 → 一套配置。
    /// 只在三套配置都没存过时兜底：有配置就以配置为准，旧日志里那笔欠压不能再被重放回来。
    /// </summary>
    public static CpuProfile? FromLegacy(CpuPowerValues v)
    {
        if (v.IsEmpty) return null;
        if (v.SplW is not null || v.SpptW is not null || v.FpptW is not null)
        {
            // 只有 AMD 三项时没有 Intel 配置可搬。
            if (v.Pl1W is null && v.Pl2W is null && v.CoreMv is null && v.CacheMv is null
                && v.GtMv is null && v.GtUnsliceMv is null && v.SaMv is null && v.ECacheMv is null)
                return null;
        }

        var p = new CpuProfile(
            v.Pl1W, v.Pl2W, v.CoreMv, v.CacheMv, v.ECacheMv,
            v.GtMv, v.GtUnsliceMv, v.SaMv);
        return p.IsEmpty ? null : p;
    }

    /// <summary>日志 / 界面说明用的一行摘要。</summary>
    public string Summary()
    {
        var parts = new List<string>();
        if (Pl1W is { } a && Pl2W is { } b) parts.Add($"功耗墙 {a} / {b} W");
        foreach (var w in Voltages)
            parts.Add($"{Label(w.Plane)} {CpuVoltageLimit.Label(w.MilliVolts)}");
        foreach (var z in ZeroPlanes)
            parts.Add($"{Label(z)} 不偏移");
        if (ReleaseAmdOverrides) parts.Add("AMD EC 覆盖交回固件默认");
        if (Amd is { } amd) parts.Add(amd.Summary());
        return parts.Count == 0 ? "跟随固件" : string.Join(" · ", parts);
    }

    private static string Label(CpuVoltagePlane plane) => plane switch
    {
        CpuVoltagePlane.Core => "Core",
        CpuVoltagePlane.Cache => "P Cache",
        CpuVoltagePlane.Gt => "GT",
        CpuVoltagePlane.GtUnslice => "GT Unslice",
        CpuVoltagePlane.Sa => "SA",
        CpuVoltagePlane.ECache => "E Cache",
        _ => plane.ToString(),
    };
}
