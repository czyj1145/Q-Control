using QControl.Core.Power;
using QControl.Hal.PawnIo;
// ⚠️ `PawnIo` 既是命名空间又是类名，直接写 PawnIo.Xxx 会撞成命名空间；用别名钉死（与 MsrAccess 同）。
using PawnIoApi = QControl.Hal.PawnIo.PawnIo;

namespace QControl.Hal.Msr;

/// <summary>
/// MCHBAR 里的 `PKG_POWER_LIMIT`（MMIO 镜像，offset `0x59A0`）—— **BIOS/DPTF 在运行时维护的那一份 PL**。
///
/// 为什么要读这一份（2026-11-29 用户实测）：
///   HWiNFO 的「PL1 功耗限制（静态）」读 MSR `0x610`，本机恒 110/157；
///   「PL1 功耗限制（**动态**）」读的就是这份 MMIO —— 原厂切办公 / 游戏 / 狂暴只改它
///   （实测 35 / 55 / 110），**不写 MSR**。CPU 取两者中更严的一份 ⇒ 软件把 MSR 调得比它高不会生效。
///   以前只能靠机型档案里写死的实测值，现在直接读真值（档案退化成"读不到时的兜底"）。
///
/// ⚠️ **只读，不做 ThrottleStop 的「MMIO Lock」**：PawnIO 官方 `IntelMCHBAR` 模块只暴露
///   `ioctl_read_dword` / `ioctl_read_qword` / `ioctl_get_mchbar_addr`，**没有写入口**
///   ⇒ 没法像 TS 那样把 MMIO 的 PL 设成无限制并置锁位（那才是"让 MSR 设多少就生效多少"的做法）。
///   自写 PawnIO 模块需要官方签名私钥，不可行。想要放开某档功耗，只能改 EC 档位/原厂软件。
///
/// ⚠️ 读不到（非 Intel / 老平台 / 模块装不上 / MCHBAR 未使能）一律 null，
///   **绝不拿档案值冒充实时值** —— 上层要区分"实时读到"与"档案兜底"看 `Source` 字段。
/// </summary>
public static class MchBarPowerLimit
{
    /// <summary>MCHBAR 里 PKG_POWER_LIMIT 的偏移。Sandy Bridge 起沿用，与 MSR `0x610` 同位域。</summary>
    public const int Offset = 0x59A0;

    /// <summary>这一份的来源（诊断 / 采集包用）。</summary>
    public enum PlSource
    {
        /// <summary>实时读 MCHBAR 拿到的。</summary>
        Mmio,

        /// <summary>读不到，退回机型档案里的实测值。</summary>
        Profile,
    }

    private static readonly object Gate = new();
    private static PawnIoModule? _mod;
    private static bool _tried;
    private static long _retryAt;
    private static string? _detail;

    /// <summary>上一次不可用的原因（人话，诊断口用）。</summary>
    public static string? LastError { get { lock (Gate) { return _detail; } } }

    /// <summary>通道能不能用。失败后 60 秒再试，不每拍撞设备（与 <see cref="MsrAccess"/> 同节奏）。</summary>
    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                if (_mod is not null) return true;
                if (_tried && Environment.TickCount64 < _retryAt) return false;
                return TryLoadLocked();
            }
        }
    }

    private static bool TryLoadLocked()
    {
        _tried = true;
        _retryAt = Environment.TickCount64 + 60_000;

        if (!PawnIoApi.Available)
        {
            _detail = PawnIoApi.LastError ?? "PawnIO 设备打不开（没安装，或当前不是管理员）";
            return false;
        }

        _mod = PawnIoApi.LoadModule("IntelMCHBAR");
        if (_mod is null)
        {
            _detail = PawnIoApi.LastError ?? "IntelMCHBAR 模块装不上（非 Intel 或平台不支持）";
            return false;
        }

        _detail = null;
        return true;
    }

    /// <summary>
    /// 读这份 PL。null = 读不到 / 整个寄存器是 0（没初始化）。
    /// 使能位（bit15 / bit47）照样解出来 —— 它为 0 时这一份不生效，上层不能拿它当"实际上限"。
    /// </summary>
    public static PkgPowerLimitState? Read()
    {
        lock (Gate)
        {
            if (_mod is null && !TryLoadLocked()) return null;
            if (_mod is null) return null;

            if (!_mod.TryExecute("ioctl_read_qword", [Offset], 1, out var o, out _))
            {
                _detail = "读 MCHBAR 0x59A0 被拒（模块不放行这个偏移）";
                // 驱动重装 / 睡眠唤醒后句柄与 MCHBAR 映射都可能失效：丢掉缓存的模块，
                // 60 秒后重新加载。以前这里只记一句原因、把模块钉死到进程退出 ——
                // 那种情况下界面会一直读不到 PL2，只能重启程序（2026-12-03）。
                DropLocked();
                return null;
            }

            var raw = o[0];
            // 全 0 = 这份没被初始化（或读坏了）。按位域解出来是 PL1 0 W / PL2 0 W，
            // 那个数不可能生效，却会让界面摆一句"实际 0 W"。宁可当作读不到（与 MSR 同一条规矩）。
            if (raw == 0) return null;

            var st = PkgPowerLimitBits.Decode(raw, PkgPowerLimitMsr.Unit);

            // ⚠️ 合理性校验（2026-11-29，为"别的机型"加）：`0x59A0` 只在本机（Raptor Lake）
            //    验过。别的 Intel 平台若偏移不同，解出来的就是完全无意义的数 ——
            //    那种值一旦流到界面就是"实际 37 W"这种假状态，甚至会被当成默认值写进 MSR。
            //    判据与固件墙同一套：PL1 在 [15, 硬顶]、PL2 要么没设（0）要么 ≥ PL1 且不超硬顶。
            var okPl1 = st.Pl1Watts is >= CpuPowerLimit.Pl1Min and <= CpuPowerLimit.HardMax;
            var okPl2 = st.Pl2Watts == 0
                        || st.Pl2Watts is >= CpuPowerLimit.Pl2Min and <= CpuPowerLimit.HardMax
                           && st.Pl2Watts >= st.Pl1Watts;
            return okPl1 && okPl2 ? st : null;
        }
    }

    /// <summary>
    /// 丢掉缓存的模块并立即允许重试（唤醒 / 驱动重装 / 用户点「重读通道」时用）。
    /// 正常情况下 Read 失败已经会自动丢弃 + 60 秒退避，这里只是把退避清零。
    /// </summary>
    public static void Reset()
    {
        lock (Gate)
        {
            try { _mod?.Dispose(); } catch { /* 设备已经没了，关不掉也无所谓 */ }
            _mod = null;
            _tried = false;
            _retryAt = 0;
            _detail = null;
        }
    }

    /// <summary>丢弃失效的模块，60 秒后重新加载（调用方已持锁）。</summary>
    private static void DropLocked()
    {
        try { _mod?.Dispose(); } catch { }
        _mod = null;
        _tried = true;
        _retryAt = Environment.TickCount64 + 60_000;
    }
}
