using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QControl.Core.Model;

/// <summary>
/// 把 JSON 节点当数字读 —— **不分配字符串**。
///
/// <para>
/// 为什么需要它：项目里原来有十来处 `double.TryParse(n.ToJsonString(), ...)`。那个写法
/// 是对的（`TryGetValue&lt;double&gt;` **不做跨数值类型转换**：`JsonValue.Create(1)` 底层是
/// Int32，取 double 会返回 false，于是 `"enabled": 1` 被静默当成假 —— 见
/// `QControl.Core.Devices.Device.Truthy` 的注释），但代价是**每读一个数就分配一个字符串**
/// 再解析一遍。
/// </para>
/// <para>
/// 而这条路在热路径上：采样线程每拍要从快照里读十来个数，`/api/history` 一次要读
/// 300 点 × 6 个数，风扇曲线每秒读一次温度。托盘常驻 50 分钟实测累计分配 307 MB
/// （≈ 52 KB/拍），其中这一类的白烧占一部分；分配量又会把 gen0 预算往上顶
/// （见 `QControl.App.csproj` 里 `System.GC.Gen0Size` 那段实测）。
/// </para>
/// <para>
/// 做法：先按**装箱类型**逐个试 `TryGetValue`（都是原地取值，零分配），
/// 全都不是已知数值类型时才退回文本解析 —— 那条分支只在遇到自定义类型包装时才会走到。
/// 语义与旧写法一致：只认 <see cref="JsonValueKind.Number"/>，其余一律"读不到"。
/// </para>
/// </summary>
public static class JsonNumbers
{
    /// <summary>
    /// 数字节点 → double；不是数字节点 / 解析不出来 ⇒ null。
    /// 非有限数（NaN / ±∞，只可能来自内存写值，JSON 文本里不存在）也一律 ⇒ null。
    /// </summary>
    public static double? Of(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.GetValueKind() != JsonValueKind.Number) return null;
        if (!TryPrimitive(v, out var d)) return FallbackText(node);
        // `JsonValue.Create(double.NaN)` 这类内存写值：文本解析分支其实认得
        // （NumberStyles.Float 收 NaN/Infinity），但调用方普遍拿它转 int，会静默溢出成
        // int.MinValue —— 与「荒谬的数值不能被当成一个正常的小数字」的口径一致，统一挡掉。
        return double.IsFinite(d) ? d : null;
    }

    /// <summary>
    /// 同上，但要一个兜底值（风扇曲线那种"读不到就用上次的数"的调用点用这个）。
    /// </summary>
    public static double Or(JsonNode? node, double fallback)
        => Of(node) ?? fallback;

    /// <summary>
    /// 数字节点 → long。整数型装箱直接取；double 装箱要求**值本身是整数**（小数一律拒绝，
    /// 绝不静默截断）。越界 / 非数字节点 ⇒ null。
    /// </summary>
    public static long? Int64Of(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.GetValueKind() != JsonValueKind.Number) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (Of(node) is not { } d || d != Math.Truncate(d) || d < long.MinValue || d > long.MaxValue)
            return null;
        return (long)d;
    }

    /// <summary>
    /// 读一个 16 位无符号整数。**小数一律拒绝**，绝不静默截断。
    ///
    /// ⚠️ EC 调试口 / arm 口原来只判 `0~65535` 就 `(ushort)` 强转：`768.9` 会变成 768。
    ///    用户以为 arm 的是一条命令、实际授权的是另一条；`args` 早就有同样的整数校验，
    ///    命令号与组号没理由例外（本轮审查）。
    /// </summary>
    public static bool TryUInt16(JsonNode? node, out ushort value)
    {
        value = 0;
        if (Of(node) is not { } d) return false;
        if (!double.IsFinite(d) || d < 0 || d > ushort.MaxValue) return false;
        if (d != Math.Truncate(d)) return false;
        value = (ushort)d;
        return true;
    }

    /// <summary>
    /// 按装箱类型试取。顺序按"项目里实际会出现的类型"排：解析来的 JSON 数字是
    /// JsonElement（`TryGetValue&lt;double&gt;` 直接支持），我们写回去的
    /// `JsonValue.Create(...)` 则是 int / long / double / decimal 这几种。
    /// </summary>
    private static bool TryPrimitive(JsonValue v, out double d)
    {
        if (v.TryGetValue<double>(out var dv)) { d = dv; return true; }
        if (v.TryGetValue<long>(out var lv)) { d = lv; return true; }
        if (v.TryGetValue<ulong>(out var uv)) { d = uv; return true; }
        if (v.TryGetValue<decimal>(out var mv)) { d = (double)mv; return true; }
        if (v.TryGetValue<int>(out var iv)) { d = iv; return true; }
        if (v.TryGetValue<uint>(out var uiv)) { d = uiv; return true; }
        if (v.TryGetValue<float>(out var fv)) { d = fv; return true; }
        if (v.TryGetValue<short>(out var sv)) { d = sv; return true; }
        if (v.TryGetValue<ushort>(out var usv)) { d = usv; return true; }
        if (v.TryGetValue<byte>(out var byv)) { d = byv; return true; }
        if (v.TryGetValue<sbyte>(out var sbv)) { d = sbv; return true; }
        d = 0;
        return false;
    }

    /// <summary>
    /// 最后一道兜底：节点是数字但底层是自定义类型包装（`JsonValue.Create((object)…)`）。
    /// 这里会分配一个字符串，但这条分支在本项目里**一次都不会走到** —— 留着是为了
    /// "读不到一个本来能读的数"永远不发生在生产路径上。
    /// </summary>
    private static double? FallbackText(JsonNode node)
        => double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                           out var d) ? d : null;
}
