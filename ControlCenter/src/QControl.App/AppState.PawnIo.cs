using System.Text.Json.Nodes;
using QControl.Hal.Nvml;
using QControl.Hal.PawnIo;

namespace QControl.App;

/// <summary>
/// AppState 分片：**PawnIO 通道的持有与自愈**。
///
/// PawnIO 是 Q-Control 现在读 CPU 温度 / PCH 温度 / 封装功耗的 ring0 通道
/// （见 `QControl.Hal.PawnIo` 的类注释：为什么是它、为什么不能自己签驱动）。
/// 这一片的职责只有三件：
/// <list type="number">
/// <item>懒创建：第一次要读数时才开设备、装模块（开设备 + 装两个模块约几毫秒）；</item>
/// <item>失败冷却：没装 PawnIO 的机器上不该每拍都去撞 CreateFile —— 失败后 60 秒再试；</item>
/// <item>句柄失效重建：设备被停/驱动升级后旧句柄会一直报错，连续失败 N 次就丢掉重来。</item>
/// </list>
///
/// ⚠️ 这里**只管读**。PL 那种写操作不许走这条（另有一套带闸的路径）。
/// ⚠️ 拿不到就返回 null，调用方退回 EC / 原生的 NVML —— 绝不拿 0 顶替。
/// </summary>
public sealed partial class AppState
{
    /// <summary>本机 CPU 是不是 AMD（CPUID 厂商串 AuthenticAMD）。</summary>
    internal bool IsAmdPlatform => QControl.Hal.Sensors.CpuSensors.IsAmd;

    /// <summary>
    /// 本机档案声明的 AMD 功耗写入白名单（`power.amd_ppt`）。null = 档案没声明 / 写坏。
    /// 白名单来自机型档案而不是代码；最终可写还要过 <see cref="AmdPptSupported"/>。
    /// </summary>
    internal QControl.Core.Power.AmdPowerDeviceProfile? AmdPptProfile
        => QControl.Hal.PawnIo.AmdDragonRangePower.MatchProfile(_device.Raw["power"]);

    /// <summary>
    /// AMD CPU 功耗配置是否可用：必须是 AMD 处理器、机型档案已验且型号名命中 calibrated_for，
    /// 并且档案 `power.amd_ppt` 的协议与硬件身份（CPU / 主板 / BIOS）精确命中。
    /// 其它 AMD 机型一律 false（只显示读数，一个字节都不写）。
    /// </summary>
    internal bool AmdPptSupported => IsAmdPlatform
        && _device is { Verified: true, CalibratedForMachine: true }
        && AmdDragonRangePower.IsSupported(AmdPptProfile);

    private readonly object _pawnGate = new();
    private PawnIoSensors? _pawn;
    private PawnIoGpuThermal? _gpuThermal;
    private NvApiHotspot? _nvApiHotspot;
    private long _pawnRetryAt;          // 这个时刻之前不再尝试创建
    private long _gpuThermalRetryAt;
    private long _nvApiRetryAt;
    private int _pawnFailStreak;        // 已建好的实例连续读失败次数
    private volatile bool _pawnProbed;  // 诊断口用：试过没有
    private string? _pawnDetail;        // 上一次为什么不可用（人话）

    /// <summary>创建失败后的冷却时间（毫秒）。</summary>
    private const int PawnRetryCooldownMs = 60_000;

    /// <summary>
    /// 取 NVIDIA GPU 热区读数器（官方 <c>Nvidia.bin</c>）；没有独显 / 驱动不可用 ⇒ null。
    ///
    /// 与 <see cref="Pawn()"/> 分开持有的理由：GPU 热区与 CPU 平台无关（AMD + NVIDIA
    /// 也该能读），且模块加载失败的冷却互不影响。失败同样 60 秒后再试，绝不每拍撞 CreateFile。
    /// </summary>
    private PawnIoGpuThermal? GpuThermal()
    {
        var cur = _gpuThermal;
        if (cur is not null) return cur;
        if (_disposed) return null;
        if (Environment.TickCount64 < Interlocked.Read(ref _gpuThermalRetryAt)) return null;

        lock (_pawnGate)
        {
            if (_gpuThermal is not null) return _gpuThermal;
            if (_disposed) return null;
            if (Environment.TickCount64 < _gpuThermalRetryAt) return null;

            var made = PawnIoGpuThermal.TryCreate();
            if (made is null)
            {
                Interlocked.Exchange(ref _gpuThermalRetryAt, Environment.TickCount64 + PawnRetryCooldownMs);
                return null;
            }
            _gpuThermal = made;
            Console.WriteLine(Loc.T($"[pawnio] GPU 热区就绪：{made.Bdf}（Nvidia.bin）"));
            return made;
        }
    }

    /// <summary>
    /// 取 50 系之前 NVIDIA 独显的热点读数器（驱动自带 <c>nvapi64.dll</c>）。
    /// 只有 PawnIO GB20x 热区没命中（即不是 50 系）时才尝试；失败同样 60 秒冷却。
    /// ⚠️ GB20x 一旦命中就绝不调用本类：50 系的 NVAPI 私有热通道已被锁定，
    ///    槽位 9 返回的是核心温度，拿它当热点会报出偏低的假值。
    /// </summary>
    private NvApiHotspot? LegacyGpuHotspot()
    {
        if (_gpuThermal is not null) return null;
        var cur = _nvApiHotspot;
        if (cur is not null) return cur;
        if (_disposed) return null;
        if (Environment.TickCount64 < Interlocked.Read(ref _nvApiRetryAt)) return null;

        lock (_pawnGate)
        {
            if (_gpuThermal is not null) return null;
            if (_nvApiHotspot is not null) return _nvApiHotspot;
            if (_disposed) return null;
            if (Environment.TickCount64 < _nvApiRetryAt) return null;

            var made = NvApiHotspot.TryCreate();
            if (made is null)
            {
                Interlocked.Exchange(ref _nvApiRetryAt, Environment.TickCount64 + PawnRetryCooldownMs);
                return null;
            }
            _nvApiHotspot = made;
            Console.WriteLine(Loc.T($"[nvapi] GPU 热点就绪：bus {made.Bus}（nvapi64.dll）"));
            return made;
        }
    }

    /// <summary>GPU 热点温度（℃）与来源：50 系走 PawnIO 热区，之前的 NVIDIA 卡走 NVAPI 私有热通道。</summary>
    private (double? Value, string? Source) GpuHotspot()
    {
        if (GpuThermal()?.HotspotC() is { } pawn) return (pawn, "pawnio");
        if (LegacyGpuHotspot()?.HotspotC() is { } nvapi) return (nvapi, "nvapi");
        return (null, null);
    }

    /// <summary>
    /// 取一个可用的 PawnIO 读数器；没有就 null。首次调用会真去开设备（要提权），
    /// 失败后 60 秒内直接返回 null，不再打扰系统。
    /// </summary>
    private PawnIoSensors? Pawn()
    {
        // AMD 平台没有 Intel MSR 语义：PawnIO 的 IntelMSR 读数模块不在这条路上用
        // （温度取自 EC、功耗取自 Windows 能量计）。SMU 只在 CPU 功耗配置里按需查询。
        if (IsAmdPlatform) return null;
        var cur = _pawn;
        if (cur is not null) return cur;
        if (_disposed) return null;                 // 退出收尾已释放句柄：不再新建（否则又漏一份）
        if (Environment.TickCount64 < Interlocked.Read(ref _pawnRetryAt)) return null;

        lock (_pawnGate)
        {
            if (_pawn is not null) return _pawn;
            if (_disposed) return null;
            if (Environment.TickCount64 < _pawnRetryAt) return null;

            _pawnProbed = true;
            var made = PawnIoSensors.TryCreate();
            if (made is null)
            {
                _pawnDetail = PawnIo.LastError;
                Interlocked.Exchange(ref _pawnRetryAt, Environment.TickCount64 + PawnRetryCooldownMs);
                // 只在第一次失败时说一句：没装的机器上这行不该反复刷屏
                if (_pawnFailStreak++ == 0)
                    Console.WriteLine(Loc.T("[pawnio] 不可用：") + (PawnIo.LastError ?? Loc.T("未知原因"))
                                      + Loc.T("（CPU/PCH 温度与功耗退回 EC/原生）"));
                return null;
            }

            _pawn = made;
            _pawnFailStreak = 0;
            _pawnDetail = "已就绪";
            Console.WriteLine(Loc.T($"[pawnio] 就绪：TjMax={made.TjMax}℃")
                              + Loc.T($"，PCH 路线={made.PchRoute}")
                              + (made.TjMax > 0 ? "" : Loc.T("（温度这条不可用）")));
            return made;
        }
    }

    /// <summary>诊断口：`/api/debug/pawnio` 与采集包用的状态。</summary>
    private (bool Probed, bool Ready, string? Detail) PawnState()
        => (_pawnProbed, _pawn is not null, _pawnDetail);

    /// <summary>
    /// `GET /api/debug/pawnio` 与采集包里 `pawnio` 段的内容。
    ///
    /// 为什么必须有：PCH 温度、CPU 电压、PL1·PL2
    /// 现在**只有这一条来源**。采集包里若只写"这几项是空的"，读的人没法区分
    /// 「驱动没装」「没提权」「不是 Intel」「模块加载失败」—— 这里一次说清，
    /// 并且顺手报出各项读数到底读到了没有。
    /// </summary>
    public JsonObject PawnioDiag()
    {
        if (IsAmdPlatform)
        {
            // 这条诊断不许发邮箱命令（SMU 只在用户操作 CPU 功耗配置时查询），只报驱动是否可用。
            var opened = PawnIo.Available;
            var amdReads = new JsonObject();
            // GPU 热区与 CPU 平台无关：AMD + NVIDIA 的机器同样能读。
            var (amdHotspot, amdHotspotSrc) = GpuHotspot();
            if (amdHotspot is { } amdhs) amdReads["gpu_hotspot"] = amdhs;
            if (GpuThermal()?.MemTempC() is { } amdmt) amdReads["gpu_mem_temp"] = amdmt;
            return new JsonObject
            {
                ["ok"] = opened,
                ["probed"] = true,
                ["detail"] = opened ? "PawnIO 可用。AMD 温度取自 EC，功耗取自 Windows 能量计。SMU 仅在 CPU 功耗配置中按需查询。"
                                    : PawnIo.LastError,
                ["lib"] = PawnIo.LibPath,
                ["gpu_thermal_bdf"] = _gpuThermal?.Bdf,
                ["gpu_hotspot_source"] = amdHotspotSrc,
                ["amd_cpu_supported"] = AmdPptSupported,
                ["reads"] = amdReads,
            };
        }
        var (probed, ready, detail) = PawnState();
        var pawn = Pawn();

        var reads = new JsonObject();
        if (pawn is not null)
        {
            if (pawn.CpuTempC() is { } ct) reads["cpu_temp"] = ct;
            if (pawn.PchTempC() is { } pt) reads["pch"] = pt;
            if (pawn.PkgPowerW() is { } pw) reads["cpu_power"] = Math.Round(pw, 1);
            if (pawn.CpuVoltageV() is { } cv) reads["cpu_voltage"] = Math.Round(cv, 3);
            if (pawn.ReadPowerLimits() is { } pl)
            {
                reads["pl1"] = pl.Pl1;
                reads["pl2"] = pl.Pl2;
            }
        }
        var (hotspot, hotspotSrc) = GpuHotspot();
        if (hotspot is { } ghs) reads["gpu_hotspot"] = ghs;
        if (GpuThermal()?.MemTempC() is { } gmt) reads["gpu_mem_temp"] = gmt;

        return new JsonObject
        {
            ["ok"] = ready,
            ["probed"] = probed,
            ["detail"] = detail ?? PawnIo.LastError,
            ["lib"] = PawnIo.LibPath,
            ["tjmax"] = pawn?.TjMax is { } tj && tj > 0 ? tj : null,
            ["pch_route"] = pawn?.PchRoute is { } r && r > 0 ? r : null,
            ["gpu_thermal_bdf"] = _gpuThermal?.Bdf,
            ["gpu_hotspot_source"] = hotspotSrc,
            ["reads"] = reads,
        };
    }
}
