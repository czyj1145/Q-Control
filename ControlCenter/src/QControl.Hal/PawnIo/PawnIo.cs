using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace QControl.Hal.PawnIo;

/// <summary>
/// PawnIO（namazso）驱动的最小托管封装：`open → load(模块) → execute(ioctl)`。
///
/// **为什么是它**（2026-11-27 定）：读 CPU 的 DTS 温度 / RAPL 功耗 / PL 墙都必须在
/// ring0 读 MSR，而 Windows 上能**随包分发**的 ring0 通道只剩 PawnIO：
///   · WinRing0 已被微软列进易受攻击驱动黑名单（CVE-2020-14979），2025-03 起
///     Defender 直接隔离 —— 老方案不能用；
///   · 自己做驱动要 EV 证书 + Partner Center attestation，个人项目走不通；
///   · PawnIO 的驱动由作者签名、兼容 HVCI，暴露的是"签名字节码模块 + 窄接口"
///     （读这一条 MSR、读那个 MMIO），不是裸 ring0，所以能过审也能分发。
/// 本项目**不自己写模块**，只用官方 <c>IntelMSR</c> / <c>IntelPCHThermal</c>
/// （LGPL-2.1-or-later，见 <c>third_party/pawnio/COPYING</c>）。
///
/// **它必须已经装好**：本类只负责"打开设备"，不负责安装（安装由安装器的
/// <c>PawnIoInstall</c> 负责：随包分发官方 inf/sys/cat，装的时候注册）。
/// 设备打不开时所有读取一律返回 null，上层据此退回 EC / 原生读数 —— 绝不假装有数。
///
/// ⚠️ 打开设备需要管理员（ACL 只给 Administrators / SYSTEM）。Q-Control 平时就是
///    提权跑的（计划任务 Highest），所以正常路径没问题；用源码副本以普通权限调试时
///    会拿到 `E_ACCESSDENIED(0x80070005)`，那种情况按"不可用"处理即可。
/// </summary>
public static class PawnIo
{
    private const string LibName = "PawnIOLib.dll";

    /// <summary>
    /// 库的搜索顺序：**先程序目录**（安装器会把 `PawnIOLib.dll` 释放到
    /// `&lt;安装目录&gt;\PawnIO\`，随包分发、版本可控），再退回官方安装器留下的目录。
    /// </summary>
    private static readonly string[] DefaultDirs = BuildDirs();

    private static string[] BuildDirs()
    {
        var list = new List<string>();
        var exeDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(exeDir))
        {
            list.Add(Path.Combine(exeDir, "PawnIO"));
            list.Add(exeDir);
        }
        list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"));
        list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PawnIO"));
        return list.ToArray();
    }

    private static readonly object Gate = new();

    private static IntPtr _lib;
    private static bool _libTried;
    private static string? _libPath;

    private static OpenFn? _open;
    private static LoadFn? _load;
    private static ExecFn? _exec;
    private static CloseFn? _close;

    // 可用性缓存：0 = 没试过，1 = 可用，-1 = 不可用。冷却按原因分：
    // 设备节点不在（ERROR_FILE_NOT_FOUND）多半是驱动正在重装 / 刚被重新枚举，几秒就回来；
    // 其它（没装、没提权）没必要每拍去撞，按分钟退避。
    private static int _avail;
    private static long _availAt;

    /// <summary>`ERROR_FILE_NOT_FOUND`：设备对象不存在（驱动没加载 / PnP 正在重建节点）。</summary>
    public const int HrFileNotFound = unchecked((int)0x80070002);

    /// <summary>`E_ACCESSDENIED`：设备在，但这个进程不是管理员。</summary>
    public const int HrAccessDenied = unchecked((int)0x80070005);

    internal delegate int OpenFn(out IntPtr handle);
    internal delegate int LoadFn(IntPtr handle, byte[] blob, UIntPtr size);
    internal delegate int ExecFn(IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[]? input, UIntPtr inSize,
        ulong[]? output, UIntPtr outSize,
        out UIntPtr returnSize);
    internal delegate int CloseFn(IntPtr handle);

    /// <summary>PawnIOLib.dll 的实际路径（找不到为 null，诊断口用）。</summary>
    public static string? LibPath { get { lock (Gate) { EnsureLib(); return _libPath; } } }

    /// <summary>
    /// 设备能不能打开 —— 等价于"PawnIO 装了、而且我们是提权的"。
    /// 失败结果缓存 60 秒：没装的机器上不该每拍都去撞一次 CreateFile。
    /// </summary>
    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                var now = Environment.TickCount64;
                if (_avail == 1) return true;
                if (_avail == -1 && now - _availAt < Cooldown(LastHr)) return false;
                if (!EnsureLib()) { _avail = -1; _availAt = now; return false; }

                var hr = _open!(out var h);
                if (hr == HrFileNotFound && TryRebuildDevice())
                    hr = _open!(out h);          // 节点刚建好，立刻再开一次
                if (hr != 0)
                {
                    LastHr = hr;
                    LastError = DescribeOpenFail(hr);
                    _avail = -1;
                    _availAt = now;
                    return false;
                }
                _close!(h);
                LastHr = 0;
                LastError = null;       // 成功了就把旧错误清掉：别让界面拿着上一次的码当现状
                _avail = 1;
                return true;
            }
        }
    }

    /// <summary>上一次打开失败的原因（人话，诊断口/日志用）；成功后清空。</summary>
    public static string? LastError { get; private set; }

    /// <summary>上一次打开失败的 HRESULT（成功为 0）。调用方据此分批处理，比抠字符串稳。</summary>
    public static int LastHr { get; private set; }

    /// <summary>
    /// 失败后的探测冷却：设备节点不在 ⇒ 3 秒（可能正被重枚举 / 或已被重建，值得快试）；
    /// 其它，以及重建次数用完之后 ⇒ 60 秒。
    /// </summary>
    private static int Cooldown(int hr)
        => hr == HrFileNotFound && _rebuilds < MaxRebuilds ? 3_000 : 60_000;

    internal static string DescribeOpenFail(int hr)
        => $"打开 PawnIO 设备失败 HR=0x{hr:X8}"
           + (hr == HrAccessDenied ? "（需要管理员）"
              : hr == HrFileNotFound ? "（设备节点不在：驱动没加载，或正被重新枚举）"
              : "");

    // ---------------------------------------------------------------- 设备节点重建
    //
    // ERROR_FILE_NOT_FOUND 的含义是"设备对象不存在"。最常见的两种来源都不在服务层：
    //   ① 驱动服务在、INF 也在 DriverStore，但 Root\PawnIO 这个 PnP 设备被卸掉了
    //      （设备管理器里"卸载设备"、驱动升级中断、清理工具删节点）；
    //   ② 当初装驱动时 AddService 成功、建设备节点那一步失败。
    // 这两种情况 StartService 一点用都没有（没有设备对象可起），只能用 INF 再装一次。
    // 重建只用**随包分发在安装目录里的官方 INF**：不联网、不建服务、不改配置。
    //
    // ⚠️ 只在 0x80070002 时走这条路；每个进程最多 3 次（防止在真没法的机器上空转）。

    private const string HardwareId = @"Root\PawnIO";
    private const int InstallFlagForce = 0x00000001;
    private const int MaxRebuilds = 3;

    private static int _rebuilds;

    private static bool TryRebuildDevice()
    {
        if (_rebuilds >= MaxRebuilds) return false;
        _rebuilds++;

        var inf = Path.Combine(AppContext.BaseDirectory, "PawnIO", "pawnio.inf");
        if (!File.Exists(inf))
        {
            Console.WriteLine("[pawnio] 设备节点不在，且没有驱动包可重建：" + inf);
            return false;
        }

        try
        {
            // 必须先把 INF 收进 DriverStore。重装系统后 DriverStore 是空的，
            // 而 UpdateDriverForPlugAndPlayDevices 认的是 Windows INF 目录里的 oemXX.inf，
            // 不是安装目录里这份 —— 少这一步，重建会在"干净系统 + 老程序目录"上失败。
            var storeInf = inf;
            var buf = new StringBuilder(520);
            if (SetupCopyOEMInf(inf, null, SpostPath, 0, buf, buf.Capacity, out _, out _)
                && buf.Length > 0)
                storeInf = buf.ToString();

            var ok = UpdateDriverForPlugAndPlayDevices(
                IntPtr.Zero, HardwareId, storeInf, InstallFlagForce, out _);
            Console.WriteLine(ok
                ? "[pawnio] 设备节点已重建（Root\\PawnIO），重试打开设备"
                : $"[pawnio] 重建设备节点失败 err={Marshal.GetLastWin32Error()}"
                  + "（非管理员会被拒；装不上只是少几项读数）");
            return ok;
        }
        catch (Exception e)
        {
            Console.WriteLine("[pawnio] 重建设备节点异常：" + e.Message);
            return false;
        }
    }

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(
        IntPtr hwndParent,
        string hardwareId,
        string fullInfPath,
        int installFlags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    private const int SpostPath = 1;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupCopyOEMInf(
        string sourceInfFileName,
        string? oemSourceMediaLocation,
        int oemSourceMediaType,
        int copyStyle,
        StringBuilder? destinationInfFileName,
        int destinationInfFileNameSize,
        out int requiredSize,
        out IntPtr destinationInfFileNameComponent);

    private static bool EnsureLib()
    {
        if (_libTried) return _lib != IntPtr.Zero;
        _libTried = true;

        foreach (var dir in DefaultDirs)
        {
            var path = Path.Combine(dir, LibName);
            if (!File.Exists(path)) continue;
            try
            {
                _lib = NativeLibrary.Load(path);
                _open = Export<OpenFn>("pawnio_open");
                _load = Export<LoadFn>("pawnio_load");
                _exec = Export<ExecFn>("pawnio_execute");
                _close = Export<CloseFn>("pawnio_close");
                _libPath = path;
                return true;
            }
            catch (Exception e)
            {
                LastError = "加载 " + path + " 失败：" + e.Message;
                _lib = IntPtr.Zero;
                return false;
            }
        }

        LastError = "没找到 PawnIO（装一下 PawnIO 才有温度/功耗/PL 的 ring0 通道）";
        return false;

        T Export<T>(string name) where T : Delegate
            => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, name));
    }

    /// <summary>
    /// 开一个 executor 并把指定模块装进去。名字是**嵌入资源**里的文件名主干
    /// （`IntelMSR` / `IntelPCHThermal`）。失败返回 null，原因在 <see cref="LastError"/>。
    ///
    /// ⚠️ 一个 handle 只能装一个模块（PawnIO 的语义），调用方要几个模块就开几个。
    /// ⚠️ 这是**长驻**句柄：装模块是驱动侧分配，别每拍重来。
    /// </summary>
    public static PawnIoModule? LoadModule(string name)
    {
        var blob = ModuleBytes(name);
        if (blob is null) { LastError = "找不到模块资源：" + name; return null; }

        lock (Gate)
        {
            if (!EnsureLib()) return null;

            var hr = _open!(out var h);
            if (hr == HrFileNotFound && TryRebuildDevice())
                hr = _open!(out h);
            if (hr != 0)
            {
                LastHr = hr;
                LastError = DescribeOpenFail(hr);
                _avail = -1;
                _availAt = Environment.TickCount64;
                return null;
            }

            hr = _load!(h, blob, (UIntPtr)(uint)blob.Length);
            if (hr != 0)
            {
                _close!(h);
                LastError = $"加载模块 {name} 失败 HR=0x{hr:X8}";
                return null;
            }

            LastHr = 0;
            LastError = null;
            _avail = 1;
            return new PawnIoModule(h, name, _exec!, _close!);
        }
    }

    /// <summary>嵌入的模块字节（`QControl.Hal.PawnIo.Modules.&lt;name&gt;.bin`）。</summary>
    private static byte[]? ModuleBytes(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var res = asm.GetManifestResourceNames()
                     .FirstOrDefault(n => n.EndsWith("." + name + ".bin", StringComparison.Ordinal));
        if (res is null) return null;
        using var s = asm.GetManifestResourceStream(res);
        if (s is null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>
/// 一个装好模块的 PawnIO executor。**不要跨线程共享**（采样线程独占即可），
/// 用完 Dispose。
/// </summary>
public sealed class PawnIoModule : IDisposable
{
    private readonly IntPtr _h;
    private readonly PawnIo.ExecFn _exec;
    private readonly PawnIo.CloseFn _close;
    private bool _closed;

    internal PawnIoModule(IntPtr handle, string name, PawnIo.ExecFn exec, PawnIo.CloseFn close)
    {
        _h = handle;
        _exec = exec;
        _close = close;
        Name = name;
    }

    public string Name { get; }

    /// <summary>
    /// 执行模块里的一个 ioctl。**in/out 的元素个数必须和模块里 `DEFINE_IOCTL_SIZED`
    /// 声明的完全一致** —— 多给或少给都返回 `E_INVALIDARG(0x80070057)`，
    /// 2026-11-27 就是这么被卡了一轮（把 out 传成 8 而模块要 2）。
    /// </summary>
    public bool TryExecute(string ioctl, ulong[]? input, int outCount, out ulong[] output, out int hr)
    {
        output = Array.Empty<ulong>();
        if (_closed) { hr = unchecked((int)0x80004005); return false; }

        var buf = new ulong[outCount];
        hr = _exec(_h, ioctl, input, (UIntPtr)(uint)(input?.Length ?? 0),
                   buf, (UIntPtr)(uint)outCount, out _);
        if (hr != 0) return false;
        output = buf;
        return true;
    }

    /// <summary>读一条 MSR。模块的白名单不允许的就返回 false（不会硬失败）。</summary>
    public bool TryReadMsr(uint msr, out ulong value)
    {
        value = 0;
        if (!TryExecute("ioctl_read_msr", [msr], 1, out var o, out _)) return false;
        value = o[0];
        return true;
    }

    /// <summary>
    /// 写一条 MSR。**模块只放行它认识的寄存器**：不放行时返回 false（不是异常）。
    /// 2026-11-28 本机实测放行：0x610（PL1/PL2）、0x150（FIVR 四路电压偏移）。
    /// ⚠️ 调用方必须自己钳范围 + 写后读回校验：这里没有边界检查，写错值没人拦。
    /// </summary>
    public bool TryWriteMsr(uint msr, ulong value)
        => TryExecute("ioctl_write_msr", [msr, value], 0, out _, out _);

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _close(_h);
    }
}
