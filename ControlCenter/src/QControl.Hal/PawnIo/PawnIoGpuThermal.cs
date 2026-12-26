namespace QControl.Hal.PawnIo;

/// <summary>
/// 用官方 PawnIO <c>Nvidia.bin</c> 只读 NVIDIA GB20x（RTX 50 系）的 GPU 热点与显存温度。
///
/// **为什么是它**（2026-12-24 真机核对）：
///   · NVML 只有 <c>NVML_TEMPERATURE_GPU</c>（核心温度），<c>nvidia-smi -q -d TEMPERATURE</c>
///     在本机 RTX 5070 Ti Laptop 上显存温度是 N/A，都没有热点；
///   · 官方 <c>PawnIO.Modules</c> 0.2.12 的 <c>Nvidia.bin</c> 直接读 BAR0 + <c>0xAD0A90</c>
///     的 6 路热区寄存器（channel 0 = HWMonitor 1.65.1 显示的热点）与
///     BAR0 + <c>0x900000</c> 的 48 路显存温度传感器，且按芯片 ID 白名单放行
///     GB202/203/205/206/207，不是裸地址乱读；
///   · 本机 <c>DEV_2F18</c> 属 GB203（0x1B3），两条白名单都命中，实测读到
///     热点 63.22 ℃、显存 64~66 ℃，与核心温度 51~54 ℃ 的差值合理。
///
/// 三条纪律（与 <see cref="PawnIoSensors"/> 一致）：
/// <list type="number">
/// <item>**只读**：两个 ioctl 都只读寄存器，本类没有任何写入口；</item>
/// <item>**读不到就 null**：bit30 无效、哨兵值、越界、模块加载失败 —— 一律 null，
///   由上层整行隐藏，绝不拿 0 或上次的值顶替；</item>
/// <item>**一个模块一个句柄**：独立持有 <c>Nvidia</c>，不占用 CPU 那几路 handle。</item>
/// </list>
/// </summary>
public sealed class PawnIoGpuThermal : IDisposable
{
    private PawnIoModule? _mod;
    private readonly object _io = new();
    private int _bus = -1, _dev, _fn;
    private bool _closed;

    /// <summary>发现的 GPU PCI 地址（如 "0001:00:00"）；未发现为 null，诊断口用。</summary>
    public string? Bdf => _bus < 0 ? null : $"{_bus:0000}:{_dev:00}:{_fn:00}";

    /// <summary>建一个可用实例。模块装不上或没找到受支持的 NVIDIA GPU ⇒ null。</summary>
    public static PawnIoGpuThermal? TryCreate()
    {
        var mod = PawnIo.LoadModule("Nvidia");
        if (mod is null) return null;

        var t = new PawnIoGpuThermal { _mod = mod };
        try
        {
            if (!t.Discover())
            {
                t.Dispose();
                return null;
            }
            return t;
        }
        catch
        {
            // Discover 的 ioctl 跨 P/Invoke：异常路径也要归还驱动句柄，否则直到进程退出都占着它
            t.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 找第一块受支持的 NVIDIA 独显。ioctl 内部会逐次校验 vendor/class/内存 BAR/chip ID，
    /// 扫错位置只会返回失败，不会读到别的设备 —— 所以可以在初始化时盲扫一次并缓存 BDF，
    /// 后续每拍只用这一组地址，不依赖 WMI 或注册表里的 PCI 位置信息。
    /// </summary>
    private bool Discover()
    {
        lock (_io)
        {
            if (_closed || _mod is null) return false;

            // 笔记本独显几乎都在 01:00.0，先试它省掉一轮扫描；再按总线扫全机。
            if (TryProbe(1, 0, 0)) return true;
            for (int bus = 0; bus <= 15; bus++)
                for (int dev = 0; dev <= 7; dev++)
                {
                    if (bus == 1 && dev == 0) continue;
                    if (TryProbe(bus, dev, 0)) return true;
                }
            return false;
        }
    }

    private bool TryProbe(int bus, int dev, int fn)
    {
        if (!_mod!.TryExecute("ioctl_read_thermal_registers",
                              [(ulong)bus, (ulong)dev, (ulong)fn], 6, out var o, out _))
            return false;
        if (GpuThermalDecode.Hotspot(o) is null) return false;

        _bus = bus;
        _dev = dev;
        _fn = fn;
        return true;
    }

    /// <summary>
    /// GPU 热点温度（℃），取 channel 0（HWMonitor 口径）。
    /// 原始值要求 bit30 有效，温度 = (raw &amp; 0xFFFF) / 256.0。
    /// </summary>
    public double? HotspotC()
    {
        lock (_io)
        {
            if (_closed || _mod is null || _bus < 0) return null;
            if (!_mod.TryExecute("ioctl_read_thermal_registers",
                                 [(ulong)_bus, (ulong)_dev, (ulong)_fn], 6, out var o, out _))
                return null;
            return GpuThermalDecode.Hotspot(o);
        }
    }

    /// <summary>
    /// 显存温度（℃）：48 路传感器里取**最高**有效值（与热点同理，按最热结温报）。
    /// 不可用位置是 <c>INT32_MIN</c> 哨兵，必须跳过；全部不可用就返回 null。
    /// </summary>
    public double? MemTempC()
    {
        lock (_io)
        {
            if (_closed || _mod is null || _bus < 0) return null;
            if (!_mod.TryExecute("ioctl_read_memory_temperatures",
                                 [(ulong)_bus, (ulong)_dev, (ulong)_fn], 50, out var o, out _))
                return null;
            return GpuThermalDecode.MemTemp(o);
        }
    }

    public void Dispose()
    {
        lock (_io)
        {
            if (_closed) return;
            _closed = true;
            _mod?.Dispose();
            _mod = null;
            _bus = -1;
        }
    }
}
