using System.Runtime.InteropServices;

namespace QControl.Hal.Nvml;

/// <summary>
/// 读 **50 系之前** NVIDIA GeForce 的 GPU 热点温度：走驱动自带的 <c>nvapi64.dll</c>，
/// 不需要管理员权限、不需要 PawnIO、不碰 BAR0 MMIO。
///
/// <para>
/// 通道判定按 LACT（<c>nvapi.rs</c>）与 MangoHud（PR #2128 / #2241）的开源做法：
///   · <c>0x0BC8163D</c>（<c>ThermChannelGetInfo V2</c>）返回驱动的热通道元数据，
///     <c>primary_channel_idx[1]</c>（HOTSPOT 类型）即热点通道号；
///   · <c>0x65FE3AAD</c>（<c>ThermChannelGetStatus V2</c>）以元数据里的 mask 读 32 路 Q8.8 定点温度；
///   · 老驱动若不支持通道元数据，回退到 MangoHud 的验证值：Ampere（GA107）/ Ada（AD102）
///     上热点为 <c>temps[1]</c>（即早期 40 槽位数组的 <c>values[9]</c>）。
/// </para>
///
/// <para>
/// 50 系（GB20x）不在这里读：其热点通道元数据显示 <c>primary_channel_idx[1] = 0</c>，
/// 该通道被驱动锁成 <c>0xFF00</c>（255 ℃ 哨兵），LACT 对 Blackwell 也改走专用寄存器；
/// 本项目 50 系继续用官方 PawnIO <c>Nvidia.bin</c> 读 BAR0 热区（见 <c>PawnIoGpuThermal</c>）。
/// </para>
///
/// 三条纪律（与 <c>PawnIoGpuThermal</c> 一致）：
/// <list type="number">
/// <item>**只读**：四个入口全是查询，没有任何写入口；</item>
/// <item>**读不到就 null**：库不在、初始化失败、无效通道、哨兵 —— 一律 null，由上层整键隐藏；</item>
/// <item>**只在 PawnIO 热区不可用时创建**：GB20x 命中后永不调用本类，避免 50 系把核心温度当热点。</item>
/// </list>
/// </summary>
public sealed class NvApiHotspot : IDisposable
{
    private const uint QueryInitialize = 0x0150E828;
    private const uint QueryUnload = 0xD22BDD7E;
    private const uint QueryEnumPhysicalGpus = 0xE5AC921F;
    private const uint QueryGetBusId = 0x1BE0B8E5;
    private const uint QueryThermChannelInfo = 0x0BC8163D;
    private const uint QueryThermChannelStatus = 0x65FE3AAD;

    private const int MaxPhysicalGpus = 64;
    private const int ThermChannelTypeHotspot = 1;

    /// <summary><c>NvApiThermChannelInfo V2</c>：mask + 32 路通道元数据 + 5 类主通道索引。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ThermChannelInfo
    {
        public uint Version;
        public int Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public ThermChannel[] Channels;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 5)]
        public byte[] PrimaryChannelIdx;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] Pad;
    }

    /// <summary>单路通道元数据（84 字节 ABI）；本类只读主通道索引，不解析具体内容。</summary>
    [StructLayout(LayoutKind.Sequential, Size = 84)]
    private struct ThermChannel { }

    /// <summary><c>NvApiThermals V2</c>：mask + 32 字节保留 + 32 路 Q8.8 定点温度。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Thermals
    {
        public uint Version;
        public int Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public int[] Temps;
    }

    private static readonly uint InfoVersion = (uint)((2 << 16) | Marshal.SizeOf<ThermChannelInfo>());
    private static readonly uint StatusVersion = (uint)((2 << 16) | Marshal.SizeOf<Thermals>());

    private delegate IntPtr QueryInterfaceFn(uint id);
    private delegate int InitializeFn();
    private delegate int UnloadFn();
    private delegate int EnumPhysicalGpusFn([In, Out] IntPtr[] handles, out uint count);
    private delegate int GetBusIdFn(IntPtr handle, out uint bus);
    private delegate int GetChannelInfoFn(IntPtr handle, ref ThermChannelInfo info);
    private delegate int GetChannelStatusFn(IntPtr handle, ref Thermals thermals);

    private IntPtr _lib;
    private IntPtr _gpu;
    private GetChannelStatusFn? _getTemps;
    private UnloadFn? _unload;
    private int _mask;
    private int _channel = -1;
    private bool _closed;

    /// <summary>匹配到的物理 GPU PCI 总线号，诊断口用。</summary>
    public uint Bus { get; private set; }

    /// <summary>驱动元数据显示的热点通道号；-1 表示走 MangoHud 的回退值。</summary>
    public int Channel => _channel;

    /// <summary>建一个可用实例；没有 nvapi64.dll / 没有 NVIDIA 卡 / 热通道不可用 ⇒ null。</summary>
    public static NvApiHotspot? TryCreate()
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var dll = Path.Combine(win, "System32", "nvapi64.dll");
        if (!File.Exists(dll)) return null;

        IntPtr lib;
        try { lib = NativeLibrary.Load(dll); }
        catch { return null; }

        var t = new NvApiHotspot { _lib = lib };
        try
        {
            if (!t.Init())
            {
                t.Dispose();
                return null;
            }
            return t;
        }
        catch
        {
            // Init 会直接调 nvapi64.dll 的导出函数；异常路径也必须 NativeLibrary.Free
            t.Dispose();
            throw;
        }
    }

    private bool Init()
    {
        QueryInterfaceFn query;
        try
        {
            query = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(
                NativeLibrary.GetExport(_lib, "nvapi_QueryInterface"));
        }
        catch { return false; }

        var initialize = Get<InitializeFn>(query, QueryInitialize);
        var enumGpus = Get<EnumPhysicalGpusFn>(query, QueryEnumPhysicalGpus);
        var getBus = Get<GetBusIdFn>(query, QueryGetBusId);
        var getInfo = Get<GetChannelInfoFn>(query, QueryThermChannelInfo);
        _getTemps = Get<GetChannelStatusFn>(query, QueryThermChannelStatus);
        _unload = Get<UnloadFn>(query, QueryUnload);

        if (initialize is null || enumGpus is null || getBus is null || _getTemps is null)
            return false;
        if (initialize() != 0) return false;

        var handles = new IntPtr[MaxPhysicalGpus];
        if (enumGpus(handles, out var count) != 0 || count == 0) return false;
        // 与 NvmlOc 一致取 GPU0：笔记本单 dGPU 场景下两者是同一块卡
        _gpu = handles[0];
        if (_gpu == IntPtr.Zero) return false;
        if (getBus(_gpu, out var bus) == 0) Bus = bus;

        // 优先用驱动元数据定位热点通道（LACT 做法）
        if (getInfo is not null)
        {
            var info = new ThermChannelInfo
            {
                Version = InfoVersion,
                Reserved = new byte[32],
                Channels = new ThermChannel[32],
                PrimaryChannelIdx = Enumerable.Repeat((byte)0xFF, 5).ToArray(),
                Pad = new byte[3],
            };
            if (getInfo(_gpu, ref info) == 0
                && info.PrimaryChannelIdx is { Length: > ThermChannelTypeHotspot }
                && info.Mask != 0)
            {
                var ch = info.PrimaryChannelIdx[ThermChannelTypeHotspot];
                if (ch < 32 && (info.Mask & (1 << ch)) != 0)
                {
                    _channel = ch;
                    _mask = info.Mask;
                    return true;
                }
            }
        }

        // 老驱动不支持通道元数据：回退到 MangoHud 的 Ampere / Ada 实测槽位 temps[1]，
        // 逐位放宽 mask 直到调用被拒，取最后接受的位数。
        _channel = NvApiHotspotDecode.LegacyHotspotChannel;
        for (var bit = 0; bit < 31; bit++)
        {
            var probe = new Thermals
            {
                Version = StatusVersion,
                Mask = 1 << bit,
                Reserved = new byte[32],
                Temps = new int[32],
            };
            if (_getTemps(_gpu, ref probe) != 0)
            {
                _mask = (1 << bit) - 1;
                break;
            }
        }
        return _mask > _channel;
    }

    private static T? Get<T>(QueryInterfaceFn query, uint id) where T : Delegate
    {
        try
        {
            var p = query(id);
            return p == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        catch { return null; }
    }

    /// <summary>GPU 热点温度（℃）；通道无效 / 被锁定（0xFF00）时返回 null。</summary>
    public double? HotspotC()
    {
        // 先取局部快照：诊断口可能同时 Dispose 并把 _getTemps 置 null，
        // 两次读字段之间撞上就会在下面那句调用上抛空引用。
        var getTemps = _getTemps;
        var gpu = _gpu;
        if (_closed || gpu == IntPtr.Zero || getTemps is null || _mask == 0 || _channel < 0)
            return null;
        var t = new Thermals
        {
            Version = StatusVersion,
            Mask = _mask,
            Reserved = new byte[32],
            Temps = new int[32],
        };
        try
        {
            if (getTemps(gpu, ref t) != 0) return null;
            return NvApiHotspotDecode.Hotspot(t.Temps, _channel);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _unload?.Invoke(); } catch { }
        if (_lib != IntPtr.Zero) { try { NativeLibrary.Free(_lib); } catch { } }
        _lib = IntPtr.Zero;
        _gpu = IntPtr.Zero;
        _getTemps = null;
        _unload = null;
    }
}
