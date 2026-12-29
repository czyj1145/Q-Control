using System.Diagnostics;
using System.Text.Json.Nodes;
using QControl.Core.Localization;

namespace QControl.Hal.Sensors;

/// <summary>
/// 组装 `/api/status` 里**非 EC** 的那几段：`cpu` / `gpu` / `memory` / `battery` / `network` / `system`。
///
/// 为什么单独一个类：这些读数各自有缓存与差分状态（CPU 占用率、网络速率、满充容量），
/// 必须是**长生命周期的同一个实例**才有意义 —— 每次新建一个，占用率永远返回 0。
/// </summary>
public sealed class StatusSnapshot : IDisposable
{
    private readonly CpuSensors _cpu = new();
    private readonly GpuSensors _gpu = new();
    private readonly SystemSensors _sys = new();
    private readonly DiskSensors _disk = new();

    public StatusSnapshot() { }

    /// <summary>一次性读全。字段名与早先实现 `/api/status` 逐字一致。</summary>
    public JsonObject Read() => Read(true);

    /// <summary>
    /// 按需读：<paramref name="full"/> = false 时只取**没人看时还必须有**的那三段。
    ///
    /// 为什么要有这一档（2026-11-02）：托盘常驻时这一帧是唯一的常驻定时活动，
    /// 而 `memory` / `network` / `system` / `display` / `disk_info` 这些**只有界面会用**。
    /// 精简档保留的三段是"没有就出事"的：
    ///   · `cpu` / `gpu` —— 150 秒历史曲线的温度和功耗就是它们；缺了曲线会断线，
    ///     用户开窗时看到的正好是断的（比"晚一秒出数"难看得多）；
    ///   · `battery` —— 拔电自动切办公（`WatchPowerSource`）判的就是 `plugged`。
    /// ⚠️ 调用方要按 `demand` 决定，别在本类里猜 —— 见 `AppState` 的 `_fullUntil`。
    /// </summary>
    public JsonObject Read(bool full)
    {
        // 先读核心三段，再补展示段。调用方也可以只调 Read(false) + ReadFullExtras，
        // 在两者之间先做历史采样与 EC 相关判定（见 AppState.Status.BuildSnapshot）。
        var snap = ReadCore();
        if (full) ReadFullExtras(snap);
        return snap;
    }

    /// <summary>没人看也必须准的三段：cpu / gpu / battery。</summary>
    private JsonObject ReadCore()
    {
        var t0 = Stopwatch.GetTimestamp();
        var cpu = _cpu.Read();
        var t1 = Stopwatch.GetTimestamp();
        var gpu = _gpu.Read();
        var t2 = Stopwatch.GetTimestamp();
        var batt = _sys.Battery();
        var t3 = Stopwatch.GetTimestamp();

        UsCpu = Elapsed(t0, t1);
        UsGpu = Elapsed(t1, t2);
        UsBatt = Elapsed(t2, t3);
        UsMem = UsNet = UsSys = UsDisp = UsDisk = 0;

        return new JsonObject { ["cpu"] = cpu, ["gpu"] = gpu, ["battery"] = batt };
    }

    /// <summary>
    /// 只有界面会看的展示段。慢（磁盘 IOCTL / SMART、显示枚举）且与 EC 无关，
    /// 所以排在核心采样之后：烤机时 CPU 满载，这些段能拖到秒级，不能让它们挡住
    /// EC 往返与历史点。超过预算就跳过磁盘档案（只有硬件页用），保留空数组维持形状。
    /// </summary>
    public void ReadFullExtras(JsonObject snap)
    {
        var budget = Stopwatch.StartNew();
        var a2 = Stopwatch.GetTimestamp();
        Seg(snap, "memory", _sys.Memory);
        var a3 = Stopwatch.GetTimestamp();
        Seg(snap, "network", _sys.Network);
        var a4 = Stopwatch.GetTimestamp();
        Seg(snap, "system", _sys.System);
        var a5 = Stopwatch.GetTimestamp();
        Seg(snap, "display", DisplaySensors.Read);
        var a6 = Stopwatch.GetTimestamp();

        UsMem = Elapsed(a2, a3);
        UsNet = Elapsed(a3, a4);
        UsSys = Elapsed(a4, a5);
        UsDisp = Elapsed(a5, a6);

        if (budget.Elapsed.TotalMilliseconds > FullExtraBudgetMs)
        {
            snap["disk_info"] = new JsonArray();
            UsDisk = 0;
            return;
        }
        Seg(snap, "disk_info", DiskInfo);
        UsDisk = Elapsed(a6, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// 读一段展示数据并挂进快照；**这一段抛异常只让它自己缺席**，不影响其它段、更不影响整帧。
    ///
    /// <para>
    /// 为什么必须逐段隔离（2026-12-13 用户报「睡一夜起来整页停在读取中…、点什么都没反应」）：
    /// 展示段走的是 WMI / PDH / 磁盘 IOCTL —— 长时间待机、显卡进 D3、驱动重新枚举之后，
    /// 它们中**任意一段**都可能一直抛（曾经是整帧一起废）。
    /// 而界面拿快照的规矩是"必须是全量帧"，于是一段坏了就等于**整页永远没有数据**：
    /// 数字不出来、按钮全是初始态、点下去什么都不会发生，只有重启进程才恢复。
    /// 现在：坏的那一段整键缺席（界面按"这一段读不到"处理，与精简帧同一条路），
    /// 其它段、EC、历史采样一切照常，并且日志里留一行带原因的证据。
    /// </para>
    /// </summary>
    private static void Seg(JsonObject snap, string key, Func<JsonNode?> read)
    {
        try
        {
            if (read() is { } node) snap[key] = node;
        }
        catch (Exception e)
        {
            NoteSegFail(key, e);
        }
    }

    /// <summary>同一个展示段每 60 秒最多抱怨一行（这一段可能会每拍都失败）。</summary>
    private static void NoteSegFail(string key, Exception e)
    {
        var now = Environment.TickCount64;
        lock (SegLogGate)
        {
            if (SegLogAt.TryGetValue(key, out var last) && now - last < 60_000) return;
            SegLogAt[key] = now;
        }
        Console.Error.WriteLine(
            Loc.T($"[sample] 展示段 {key} 读取失败（这一帧里这一段缺席，其它段照常）：")
            + $"{e.GetType().Name}: {e.Message}");
    }

    private static readonly object SegLogGate = new();
    private static readonly Dictionary<string, long> SegLogAt = new(StringComparer.Ordinal);


    /// <summary>展示段的耗时预算（毫秒）。正常一排远低于这个值；超了就跳过磁盘档案。</summary>
    private const double FullExtraBudgetMs = 400;

    // ---------------------------------------------------------------- 拆账（/api/debug/mem 用）

    /// <summary>最近一帧里各子块的自耗时（微秒）。只为回答"26 ms/秒到底花在哪"，不参与逻辑。</summary>
    public long UsCpu, UsGpu, UsMem, UsBatt, UsNet, UsSys, UsDisp, UsDisk;

    /// <summary>四个展示段合计耗时（磁盘跳过时为 0），用于分辨"慢在 EC 还是慢在展示段"。</summary>
    public long UsExtras => UsMem + UsNet + UsSys + UsDisp + UsDisk;

    private static long Elapsed(long from, long to)
        => (long)((to - from) * 1_000_000.0 / Stopwatch.Frequency);

    /// <summary>
    /// 硬盘档案。静态部分走 TTL 缓存（`Win32_DiskDrive` 一次 90~165 ms）；
    /// SMART 走 `DiskSmart`（DiskInfoToolkit，5 分钟一刷）。
    /// </summary>
    public JsonArray DiskInfo()
    {
        var arr = new JsonArray();
        var usage = VolumeUsage();
        var disks = _disk.Info();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in disks)
            if (disk["volumes"] is JsonArray names)
                foreach (var name in names)
                    if (name?.ToString() is {} key && !seen.Add(key)) shared.Add(key);
        foreach (var disk in disks)
        {
            arr.Add(disk);
            if (disk["volumes"] is not JsonArray volumes) continue;
            long used = 0, capacity = 0;
            foreach (var volume in volumes)
            {
                // 跨盘卷无法可靠归到某一块物理盘，避免重复计入。
                if (volume?.ToString() is not {} name || shared.Contains(name) || !usage.TryGetValue(name, out var size))
                {
                    capacity = 0;
                    break;
                }
                used += size.Used;
                capacity += size.Capacity;
            }
            if (capacity <= 0) continue;
            disk["used_bytes"] = used;
            disk["volume_bytes"] = capacity;
        }
        return arr;
    }

    private readonly object _volumeLock = new();
    private Dictionary<string,(long Used,long Capacity)> _volumeSizes = new();
    private Task? _volumeRead;
    private long _nextVolumeRead;

    // 容量查询可能等待休眠中的磁盘。展示帧只读缓存，不在采样线程上等待。
    private Dictionary<string,(long Used,long Capacity)> VolumeUsage()
    {
        lock (_volumeLock)
        {
            if (_volumeRead is { IsCompleted:false } || Environment.TickCount64 < _nextVolumeRead)
                return _volumeSizes;
            _nextVolumeRead = Environment.TickCount64 + 10000;
            _volumeRead = Task.Run(() =>
            {
                var sizes = new Dictionary<string,(long,long)>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        try
                        {
                            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                            var total = drive.TotalSize;
                            var free = drive.TotalFreeSpace;
                            if (total > 0 && free >= 0 && free <= total)
                                sizes[drive.Name[..2]] = (total-free,total);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                lock (_volumeLock) _volumeSizes = sizes;
            });
            return _volumeSizes;
        }
    }

    /// <summary>诊断：CPU 功耗计数器到底连上没有（`null` = RAPL 不可用）。</summary>
    public string? CpuPowerSource => _cpu.PowerSource;
    public string? CpuPowerWhy => _cpu.PowerWhy;

    /// <summary>诊断：频率的 PDH 计数器连上没有（`null` = 正常；有值 = 已在走兜底口径）。</summary>
    public string? CpuClockWhy => _cpu.ClockWhy;

    public void Dispose()
    {
        _cpu.Dispose();
        _gpu.Dispose();      // 核显那条 PDH 查询（只在独显读不到时才会打开）
    }
}
