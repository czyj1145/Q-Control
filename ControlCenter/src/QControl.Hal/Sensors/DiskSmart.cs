using DiskInfoToolkit;
using QControl.Core.Localization;

namespace QControl.Hal.Sensors;

/// <summary>
/// 硬盘 SMART（温度 / 寿命 / 剩余备用 / 累计读写），走 <c>DiskInfoToolkit</c>。
///
/// **为什么要它**（2026-11-27）：自己写 IOCTL 读 NVMe SMART 这条路在本机走不通 ——
/// `IOCTL_STORAGE_QUERY_PROPERTY` 的设备级(49)和适配器级(50)协议查询分别回
/// `err=1`（不支持）和 `err=87`（参数错），`MSFT_StorageReliabilityCounter` 也是空的。
/// 而 `DiskInfoToolkit` 实测一次就全读出来了（这块 YMTC PC41Q：40 ℃ / 寿命 99 /
/// 备用 100 / 读 20108 GB / 写 10864 GB），它内部有 NVMe / ATA / SCSI / USB 桥接的
/// 完整分支 —— LibreHardwareMonitor 0.9.5+ 的 SMART 也全部委托给它。
///
/// 三条纪律：
/// <list type="number">
/// <item>**5 分钟一刷**：SMART 是慢变量（累计量只增不减），每拍去读只是白烧 IO；</item>
/// <item>**读不到就空**：不是管理员 / 没有盘 / 库抛异常 —— 一律返回空表，上层按缺失处理；
///   绝不拿 0 或者上次的值顶替（温度 0 ℃ 会被当成真读数画出去）；</item>
/// <item>**匹配用盘号**：`StorageDeviceNumber` 是物理盘号，和 `DiskSensors` 的
///   `index` 同源；型号只作兜底（同型号两块盘会张冠李戴）。</item>
/// </list>
/// </summary>
public static class DiskSmart
{
    /// <summary>一条 SMART 记录。取不到的项是 null（不是 0）。</summary>
    public sealed record Record(
        int? Index,
        string Model,
        int? Temp,
        int? Life,
        int? Spare,
        double? WritesGb,
        double? ReadsGb,
        int? PowerOnHours);

    private static readonly object Gate = new();
    private static List<Record>? _cache;
    private static long _at = long.MinValue;
    private static bool _loggedFail;

    /// <summary>SMART 的刷新间隔（毫秒）。5 分钟：累计量变化以小时计，没必要更勤。</summary>
    private const int TtlMs = 5 * 60 * 1000;

    /// <summary>取（缓存的）SMART 表。第一次调用会真去枚举磁盘，约几十毫秒。</summary>
    public static IReadOnlyList<Record> Records()
    {
        lock (Gate)
        {
            if (_cache is not null && Environment.TickCount64 - _at < TtlMs) return _cache;

            var fresh = ReadAll();
            // 读空了（普通权限 / 库没起来）不要覆盖上一次的成功结果 ——
            // 那会让界面上的温度/寿命每 5 分钟闪一下消失。
            if (fresh.Count > 0 || _cache is null) _cache = fresh;
            _at = Environment.TickCount64;
            return _cache ?? [];
        }
    }

    private static List<Record> ReadAll()
    {
        var list = new List<Record>();
        try
        {
            foreach (var disk in Storage.GetDisks())
            {
                try
                {
                    Storage.Refresh(disk, refreshSmartData: true);

                    var spare = disk.SmartAttributes?
                        .FirstOrDefault(a => a.ID == 0xE2)?.CurrentValue;

                    list.Add(new Record(
                        Index: disk.StorageDeviceNumber is { } sn ? (int)sn : null,
                        Model: disk.ProductName ?? "",
                        Temp: disk.Temperature is { } t ? (int)Math.Round((double)t) : null,
                        Life: disk.Health is { } h ? (int)Math.Round((double)h) : null,
                        Spare: spare is > 0 and <= 100 ? (int)spare : null,
                        WritesGb: disk.HostWrites is { } w ? Math.Round(w / 1e9, 1) : null,
                        ReadsGb: disk.HostReads is { } r ? Math.Round(r / 1e9, 1) : null,
                        PowerOnHours: disk.PowerOnHours is { } ph ? (int)ph : null));
                }
                catch (Exception e)
                {
                    if (!_loggedFail) { _loggedFail = true; Console.Error.WriteLine(Loc.T("[smart] 单盘读取失败：") + e.Message); }
                }
            }
        }
        catch (Exception e)
        {
            // 非管理员时这里会抛（底层 CreateFile 被拒）。说一次就够，别每 5 分钟刷屏。
            if (!_loggedFail)
            {
                _loggedFail = true;
                Console.WriteLine(Loc.T("[smart] 原生 SMART 不可用：") + e.Message + Loc.T("（按缺失处理）"));
            }
        }
        return list;
    }
}
