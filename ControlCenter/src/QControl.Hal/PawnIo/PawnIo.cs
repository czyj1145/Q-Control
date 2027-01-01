using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using QControl.Shared;
using QControl.Core.Localization;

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
/// **它必须已经装好**：正常由安装器 / 绿色版引导器注册（`src\Shared\PawnIoDriver.cs`，
/// 三处共用同一份）。运行期如果发现设备对象不见了（`ERROR_FILE_NOT_FOUND`），
/// 本类会用安装目录里的官方 INF 自愈一次 —— 但把驱动装到一台机器上终究是管理员的活，
/// 非管理员只能如实失败。设备打不开时所有读取一律返回 null，上层据此退回 EC / 原生读数
/// —— 绝不假装有数。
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
        => Loc.T($"打开 PawnIO 设备失败 HR=0x{hr:X8}")
           + (hr == HrAccessDenied ? Loc.T("（需要管理员）")
              : hr == HrFileNotFound ? Loc.T("（设备节点不在：驱动没加载，或正被重新枚举）")
              : "");

    // ---------------------------------------------------------------- 设备节点重建
    //
    // ERROR_FILE_NOT_FOUND 的含义是"设备对象不存在"。来源有三种：
    //   ① 驱动根本没装（干净系统 / 重装系统后第一次跑，`Root\PawnIO` 节点从未被创建）；
    //   ② 服务在、INF 也在 DriverStore，但那个 PnP 设备被卸掉了（设备管理器里
    //      "卸载设备"、驱动升级中断、清理工具删节点）；
    //   ③ 当初装驱动时 AddService 成功、建设备节点那一步失败。
    // 这三种 StartService 都救不了（没有设备对象可起），只能用 INF 装一次。
    //
    // ⚠️ 2026-12-03 报障「重装系统后自带 PawnIO 不可用、自己装一个官方 PawnIO 就好了」：
    //    根因就在这里 —— 以前这段只调 UpdateDriverForPlugAndPlayDevices，而那个 API
    //    **不会创建设备节点**（硬件 ID 匹配不到设备就直接 ERROR_NO_SUCH_DEVINST）。
    //    现在的实现（src\Shared\PawnIoDriver.cs）先建节点再装驱动，与安装器/引导器同一个函数。
    //
    // ⚠️ 只用**随包分发在安装目录里的官方 INF**：不联网、不改配置。
    //    每个进程最多 3 次（防止在真没法的机器上空转）。

    private const int MaxRebuilds = 3;

    private static int _rebuilds;

    private static bool TryRebuildDevice()
    {
        if (_rebuilds >= MaxRebuilds) return false;
        _rebuilds++;

        var pack = Path.Combine(AppContext.BaseDirectory, PawnIoDriver.PackDirName);
        if (!File.Exists(Path.Combine(pack, "pawnio.inf")))
        {
            Console.WriteLine(Loc.T("[pawnio] 设备节点不在，且没有驱动包可重建：") + pack);
            return false;
        }

        var ok = PawnIoDriver.Ensure(pack, m => Console.WriteLine("[pawnio] " + m));
        Console.WriteLine(ok
            ? Loc.T("[pawnio] 驱动已就位（Root\\PawnIO），重试打开设备")
            : Loc.T("[pawnio] 驱动仍不可用（装不上只是少几项读数）"));
        return ok;
    }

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
                // 加载成功但缺导出时 _lib 已经指向一份真实 DLL：必须先放掉再找下一处，
                // 否则既泄漏原生句柄，又会让搜索顺序里后面的官方安装目录永远没机会被试。
                // 这里不再 `return false` —— 循环会自然继续找下一处：搜索顺序的意义就是"前者坏了还能退后者"。
                if (_lib != IntPtr.Zero)
                {
                    try { NativeLibrary.Free(_lib); } catch { /* 放不掉也比一直占着好 */ }
                }
                _lib = IntPtr.Zero;
                _open = null;
                _load = null;
                _exec = null;
                _close = null;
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

    /// <summary>
    /// 嵌入的模块字节（合并 Brotli 包 `QControl.Hal.PawnIo.Modules.bundle.br` 解压）。
    /// 包内字节与官方 .bin 逐字节一致，签名校验照常通过；只解一次，按名字缓存。
    /// </summary>
    private static readonly Lazy<Dictionary<string, byte[]>> ModuleCache = new(LoadModuleBundle);

    private static Dictionary<string, byte[]> LoadModuleBundle()
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var s = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("QControl.Hal.PawnIo.Modules.bundle.br");
            if (s is null) return map;
            using var br = new BrotliStream(s, CompressionMode.Decompress);
            using var r = new BinaryReader(br, Encoding.UTF8);
            var count = r.ReadInt32();
            if (count < 0 || count > 256)
                throw new InvalidDataException($"模块包条目数越界（{count}）");
            for (var i = 0; i < count; i++)
            {
                var name = r.ReadString();
                if (string.IsNullOrEmpty(name))
                    throw new InvalidDataException($"第 {i} 条模块名为空");
                // 查表用的是 LoadModule("IntelMSR") 这种不带扩展名的模块名；
                // 包里的名字是文件名（曾写成 IntelMSR.bin，导致六个模块全查不到）。
                var key = Path.GetFileNameWithoutExtension(name);
                if (string.IsNullOrEmpty(key))
                    throw new InvalidDataException($"第 {i} 条模块名为空");
                var len = r.ReadInt32();
                if (len < 0 || len > 64 * 1024 * 1024)
                    throw new InvalidDataException($"模块 {name} 长度越界（{len}）");
                var bytes = r.ReadBytes(len);
                if (bytes.Length != len)
                    throw new InvalidDataException($"模块 {name} 数据被截断（{bytes.Length}/{len}）");
                map[key] = bytes;
            }
            return map;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
            // Lazy 会缓存异常：模块包损坏时必须退为空表，让 LoadModule 走原有的缺失提示
            Console.Error.WriteLine("[pawnio] 模块包损坏，按未加载处理：" + e.Message);
            return new Dictionary<string, byte[]>(StringComparer.Ordinal);
        }
    }

    /// <summary>取一份模块字节（返回独立副本，避免调用方改动影响后续加载）。</summary>
    private static byte[]? ModuleBytes(string name)
        => ModuleCache.Value.TryGetValue(name, out var bytes) ? (byte[])bytes.Clone() : null;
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
