using System.Diagnostics;

namespace QControl.Hal.PawnIo;

/// <summary>
/// 从 PawnIO 的官方模块里读 CPU / PCH 的真实传感器值：
/// DTS 温度（`IntelMSR` 0x1B1）、封装功耗（0x611 能量计数）、PL 墙（0x610）、
/// PCH 温度（`IntelPCHThermal` 的 PWRM 窗口）。
///
/// **为什么用原生通道**（2026-11-27 真机对照）：
///   · PCH 温度：两边逐拍一致，PawnIO 是每 500 ms 现读，
///     旧通道有 2 秒轮询 + 1 秒缓存 ⇒ 慢 2~3 秒；
///   · CPU 温度：PawnIO 读的是 MSR 0x1B1 的当前值（`TjMax - delta`），
///     同一条数据走旧通道时同样受 2 秒轮询限制；
///   · 用户报的「烤机时温度反应慢、曲线丢信息」根因就是这 2 秒（以及 EC 的十几秒）。
///
/// 三个纪律：
/// <list type="number">
/// <item>**只读**：本类不写任何寄存器。PL 的写入要走单独的、带闸的路径；</item>
/// <item>**读不到就 null**：模块没装、设备打不开、这个平台上 vendor 不对 —— 一律 null，
///   由上层退回 EC。绝不拿 0 或者上次的值顶替；</item>
/// <item>**一个模块一个句柄**：PawnIO 的 handle 装不了两个模块，所以这里持两个。</item>
/// </list>
/// </summary>
public sealed class PawnIoSensors : IDisposable
{
    private const uint MsrTemperatureTarget = 0x1A2;   // TjMax
    private const uint MsrPackageThermStatus = 0x1B1;  // 封装 DTS
    private const uint MsrPerfStatus = 0x198;          // 当前倍频 + VID
    private const uint MsrPkgPowerLimit = 0x610;
    private const uint MsrPkgEnergyStatus = 0x611;
    private const uint MsrRaplPowerUnit = 0x606;

    private PawnIoModule? _msr;
    private PawnIoModule? _pch;

    /// <summary>
    /// 实例级串行锁。两件事都靠它：
    ///   · 一个 PawnIO handle 只有一条命令通道（模块侧的语义），而采样线程与
    ///     `GET /api/debug/pawnio`（还有采集包）会**同时**拿同一个实例去读；
    ///   · 封装功耗是差分量，基线（<see cref="_lastEnergy"/> / <see cref="_lastEnergyAt"/>）
    ///     必须跟着这次读一起更新 —— 没有这把锁时，诊断口那一次分会把采样线程的基线换掉，
    ///     下一拍算出来的就是跨错窗口的瓦数（宁可少一拍，也不能给一个错数）。
    /// 单次 ioctl 是微秒级，整段读锁在一起的代价可以忽略。
    /// </summary>
    private readonly object _io = new();

    private int _tjMax;                 // 0 = 还没读到
    private double _energyUnit = double.NaN;   // 焦耳/计数
    private int _powerDivisor = 8;             // 1 W = 多少计数（0x606 bits 3:0，默认按本机实测的 1/8 W）
    private ulong _lastEnergy;
    private long _lastEnergyAt;
    private bool _hasEnergy;
    private bool _closed;

    /// <summary>PCH 的读取路线（1 = PCI thermal BAR0，2 = 固定 PWRM 窗口；0 = 没通）。</summary>
    public int PchRoute { get; private set; }

    /// <summary>建一个可用实例。PawnIO 不在 / 模块装不上 / 不是 Intel ⇒ null（原因看 <see cref="PawnIo.LastError"/>）。</summary>
    public static PawnIoSensors? TryCreate()
    {
        var s = new PawnIoSensors();
        try
        {
            s._msr = PawnIo.LoadModule("IntelMSR");
            if (s._msr is null) return null;

            // PCH 模块在自己的 main() 里做设备探测：不是它认识的 PCH 就直接加载失败。
            // 失败不算错（有些平台确实没有），PCH 只是少一路读数。
            s._pch = PawnIo.LoadModule("IntelPCHThermal");
            if (s._pch is not null
                && s._pch.TryExecute("ioctl_identity", null, 5, out var id, out _))
                s.PchRoute = (int)id[0];

            if (s._msr.TryReadMsr(MsrTemperatureTarget, out var t))
                s._tjMax = (int)((t >> 16) & 0xFF);

            if (s._msr.TryReadMsr(MsrRaplPowerUnit, out var u))
            {
                var esu = (int)((u >> 8) & 0x1F);
                if (esu is >= 0 and <= 20) s._energyUnit = 1.0 / (1 << esu);

                // 同一条 0x606 的 bits 3:0 是**功耗单位**（2^n 分之一瓦），0x610 里的瓦数字段靠它换算。
                // 顺手记下来：这是"这颗 CPU 的固定属性"，不必每次读墙再发一条 rdmsr。
                var psu = (int)(u & 0xF);
                if (psu is >= 0 and <= 20) s._powerDivisor = 1 << psu;
            }

            return s;
        }
        catch
        {
            // 初始化途中的 ioctl 异常不能把已装好的模块句柄留在驱动里
            s.Dispose();
            throw;
        }
    }

    /// <summary>TjMax（这台是 100 ℃）。没读到返回 0 —— 调用方据此判"温度这条不可用"。</summary>
    public int TjMax => _tjMax;

    /// <summary>
    /// CPU 封装温度（℃）。读 MSR 0x1B1：bit31 = 有效位，bits 22:16 = 离 TjMax 的差值。
    /// 这是 CPU 内部 DTS 的**当前值**，不是 EC 那个十几秒一刷的平滑值。
    /// </summary>
    public int? CpuTempC()
    {
        lock (_io)
        {
            if (_closed || _msr is null || _tjMax <= 0) return null;
            if (!_msr.TryReadMsr(MsrPackageThermStatus, out var v)) return null;
            if (((v >> 31) & 1) == 0) return null;           // 有效位没置 ⇒ 这次读的是坏值
            var delta = (int)((v >> 16) & 0x7F);
            var t = _tjMax - delta;
            return t is > 0 and <= 120 ? t : null;
        }
    }

    /// <summary>
    /// PCH 温度（℃）。两条路线：
    ///   · route 2（固定 PWRM 窗口 0xFE000000 + 0x1560）：低 8 位就是整数摄氏度；
    ///   · route 1（PCI thermal BAR0）：0.5 ℃ 分辨率、-50 ℃ 偏移（**本机没走到过，
    ///     未实测**，先按这个公式给值，越界会被上层丢掉）。
    /// </summary>
    public int? PchTempC()
    {
        lock (_io)
        {
            if (_closed || _pch is null || PchRoute == 0) return null;
            if (!_pch.TryExecute("ioctl_read_raw", null, 2, out var o, out _)) return null;

            var raw = o[0];
            var route = (int)o[1];
            var t = route switch
            {
                2 => (int)(raw & 0xFF),
                1 => (int)Math.Round((raw >> 8) * 0.5 - 50),
                _ => (int)(raw & 0xFF),
            };
            return t is > 0 and <= 120 ? t : null;
        }
    }

    /// <summary>
    /// 封装功耗（W）。用 RAPL 能量计数（0x611）算差值 —— 与封装功率同一来源
    /// 同源。第一次调用只能建基线、返回 null（没有 ΔE 就没有功率）。
    /// </summary>
    public double? PkgPowerW()
    {
        lock (_io)
        {
            if (_closed || _msr is null || double.IsNaN(_energyUnit)) return null;
            if (!_msr.TryReadMsr(MsrPkgEnergyStatus, out var e)) return null;

            var now = Stopwatch.GetTimestamp();
            var cur = e & 0xFFFFFFFF;              // 走的是 32 位计数器

            if (!_hasEnergy || _lastEnergyAt == 0)
            {
                _lastEnergy = cur;
                _lastEnergyAt = now;
                _hasEnergy = true;
                return null;                        // 这一拍只建基线
            }

            var dt = (now - _lastEnergyAt) / (double)Stopwatch.Frequency;
            if (dt < 0.2) return null;              // 太近了，噪声大

            var dE = (cur - _lastEnergy) & 0xFFFFFFFF;   // 计数器回绕也成立
            _lastEnergy = cur;
            _lastEnergyAt = now;

            var watts = dE * _energyUnit / dt;
            return watts is > 0 and < 400 ? Math.Round(watts, 1) : null;
        }
    }

    /// <summary>PL1 / PL2（瓦特）。读不到返回 null（旧机器可能不支持 0x610）。</summary>
    public (int Pl1, int Pl2)? ReadPowerLimits()
    {
        lock (_io)
        {
            if (_closed || _msr is null) return null;
            if (!_msr.TryReadMsr(MsrPkgPowerLimit, out var v)) return null;

            // ⚠️ 单位分母用 0x606 bits 3:0（构造时已记进 _powerDivisor），**别硬编码 /8**
            //    （2026-11-29 修：这里原来写死 8，换到单位不同的机型，诊断口报的瓦数就是错的）。
            var pl = QControl.Core.Power.PkgPowerLimitBits.Decode(v, _powerDivisor);
            return pl.Pl1Watts is > 0 and < 400 && pl.Pl2Watts is > 0 and < 400
                ? (pl.Pl1Watts, pl.Pl2Watts)
                : null;
        }
    }

    /// <summary>
    /// CPU 电压（V）。读 `MSR_PERF_STATUS`(0x198) 的 bits 47:32 —— 那是当前的 VID，
    /// 单位 1/8192 V（Intel SDM Vol.4）。这是**当前请求电压**，不是实测的 Vcore；
    /// 每核 0x199 的 VID 均值与这一路量级一致（差几十 mV 正常）。
    /// 注意：0x198 的 VID 字段在部分平台是"上次 C-state 退出时的值"，轻载下会比
    /// 满载低 —— 这是正常的，别拿它当功耗判据。
    /// </summary>
    public double? CpuVoltageV()
    {
        lock (_io)
        {
            if (_closed || _msr is null) return null;
            if (!_msr.TryReadMsr(MsrPerfStatus, out var v)) return null;
            var vid = (int)((v >> 32) & 0xFFFF);
            if (vid == 0) return null;
            var volts = vid / 8192.0;
            return volts is > 0.2 and < 2.0 ? Math.Round(volts, 3) : null;
        }
    }

    public void Dispose()
    {
        lock (_io)
        {
            if (_closed) return;
            _closed = true;
            _msr?.Dispose();
            _pch?.Dispose();
            _msr = null;
            _pch = null;
        }
    }
}
