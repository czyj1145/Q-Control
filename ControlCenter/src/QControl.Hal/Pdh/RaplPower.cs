using System.Text;
using System.Text.RegularExpressions;

namespace QControl.Hal.Pdh;

/// <summary>
/// CPU 封装功耗（W），来自 Windows 性能计数器 `\Energy Meter(*)\Power`。
///
/// 实测（2026-10-16，本机 i9-13900HX）：
/// <list type="bullet">
/// <item>实例有 `RAPL_Package0_DRAM / _PKG / _PP0 / _PP1 / _Total`；
///   `_PKG` = 封装（要的就是它）、`_PP0` = 计算核、`_DRAM` 本机恒 0。</item>
/// <item>单位 **mW**（实得 ~46000~54000，与 CPU Package Power 同量级）。</item>
/// <item>⚠️ **要连续采集 3 次才有有效值**：第 1 次 `CStatus` 报错、第 2 次为 0、
///   第 3 次起才是真值。所以前两轮返回 null（期间上层按缺失处理，界面不会空着）。</item>
/// <item>⚠️ 别的平台可能没有 `_PKG` ⇒ 枚举不到就整条路作废，
///   **不许拿 `_PP0`/`_Total` 冒充封装功耗** —— 那是另一个物理量。</item>
/// </list>
/// </summary>
public sealed class RaplPower : IDisposable
{
    private const string Wildcard = @"\Energy Meter(*)\Power";

    private readonly PdhCounter _counter = new(ResolvePath, PdhNative.MinCollects);

    /// <summary>最近一次失败原因（诊断口用）。</summary>
    public string? Why => _counter.Why;

    /// <summary>当前用的计数器路径（`null` = 还没打开成功）。</summary>
    public string? CounterPath => _counter.Path;

    /// <summary>当前封装功耗（W）；读不到 / 还没攒够采样返回 null。</summary>
    public double? Value()
    {
        lock (_counter)
        {
            if (!_counter.Collect()) return null;

            var st = PdhNative.PdhGetFormattedCounterValue(
                _counter.Handle, PdhNative.FmtDouble | PdhNative.FmtNoCap100, out _, out var val);

            if (st != PdhNative.ErrorSuccess || val.CStatus != 0)
            {
                // 计数器暂时失效（睡眠唤醒 / 平台模式切换）⇒ 重建查询。
                // 宁可这一轮没数，也不拿无效值当真值。
                _counter.Reset($"取值无效 st=0x{st:X} cs=0x{val.CStatus:X}");
                return null;
            }

            var w = val.DoubleValue / 1000.0;      // 计数器单位是 mW
            if (!(w >= 0.5 && w < 500)) return null;   // 0 / 越界都当「没读到」
            return w;
        }
    }

    private static string InstanceOf(string path)
    {
        var m = Regex.Match(path, @"\(([^)]*)\)");
        return (m.Success ? m.Groups[1].Value : "").ToUpperInvariant();
    }

    private static List<string> Expand()
    {
        uint need = 0;
        PdhNative.PdhExpandWildCardPathW(null, Wildcard, null, ref need, 0);
        if (need == 0) return [];

        // MULTI_SZ：每项以 \0 结尾，整块以额外一个 \0 收尾。
        // ⚠️ 必须用 char[]（不能用 StringBuilder，见 PdhNative 的注释）
        var buf = new char[need];
        if (PdhNative.PdhExpandWildCardPathW(null, Wildcard, buf, ref need, 0) != 0)
            return [];

        var all = new string(buf, 0, (int)Math.Min(need, (uint)buf.Length));
        return all.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static (string? Path, string? Error) ResolvePath()
    {
        var paths = Expand();
        var pkg = paths.Where(p =>
        {
            var inst = InstanceOf(p);
            return inst.EndsWith("_PKG", StringComparison.Ordinal) || inst == "PKG";
        }).ToList();

        // 只枚举到一个实例 ⇒ 认它（别的平台命名不同）
        if (pkg.Count == 0 && paths.Count == 1) pkg = paths;

        return pkg.Count == 0
            ? (null, $"没枚举到 PKG 实例（共 {paths.Count} 个）")
            : (pkg[0], null);
    }

    public void Dispose()
    {
        lock (_counter) _counter.Reset("disposed");
    }
}
