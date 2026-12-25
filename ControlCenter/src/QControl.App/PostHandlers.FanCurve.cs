using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.Core.Model;

namespace QControl.App;

internal static partial class PostHandlers
{
    // ================================================================ 风扇曲线配置

    /// <summary>
    /// `body: {source, curve, bind_mode, temp_wall, mode_curves, mode, fixed_mode}`。
    ///
    /// ⚠️ 校验失败一律回 **200 + ok:false**（与早先实现一致），不是 400 ——
    ///    这是"业务拒绝"（曲线格式不对），不是"请求形状不对"。
    ///    界面据此弹"保存失败 + 原因"。
    /// </summary>
    private static ApiResponse FanConfig(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        if (!TryCurve(body["curve"], out var curve, out var cerr))
            return Ok(FailObj("曲线格式错误：" + cerr));

        // 2026-10-23 起按原厂拆成 CPU / GPU 两条曲线（见 FanCurveEngine 顶部注释）
        if (!TryCurve(body["curve_cpu"], out var curveCpu, out var cerrCpu))
            return Ok(FailObj("CPU 曲线格式错误：" + cerrCpu));
        if (!TryCurve(body["curve_gpu"], out var curveGpu, out var cerrGpu))
            return Ok(FailObj("GPU 曲线格式错误：" + cerrGpu));

        // 第三路（SYS）：空数组是**有语义**的 —— "这一路交回 EcHal 的兜底"，
        // 引擎据此删掉 curve_sys。所以必须分清「没带这个键」和「显式给了 []」：
        // TryCurve 对两者都返回空列表，直接传进去会让每次保存 CPU 曲线都顺手删掉 SYS 曲线。
        List<CurvePoint>? curveSys = null;
        if (body["curve_sys"] is not null)
        {
            if (!TryCurve(body["curve_sys"], out var parsedSys, out var cerrSys))
                return Ok(FailObj("SYS 曲线格式错误：" + cerrSys));
            curveSys = parsedSys;
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcs = null;
        if (body["mode_curves"] is { } mcn)
        {
            if (mcn is not JsonObject mo) return Ok(FailObj("mode_curves 必须是对象"));
            mcs = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in mo)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} 曲线格式错误：{e2}"));
                mcs[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsCpu = null;
        if (body["mode_curves_cpu"] is { } mcnCpu)
        {
            if (mcnCpu is not JsonObject moCpu) return Ok(FailObj("mode_curves_cpu 必须是对象"));
            mcsCpu = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moCpu)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} CPU 曲线格式错误：" + e2));
                mcsCpu[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsGpu = null;
        if (body["mode_curves_gpu"] is { } mcnGpu)
        {
            if (mcnGpu is not JsonObject moGpu) return Ok(FailObj("mode_curves_gpu 必须是对象"));
            mcsGpu = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moGpu)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} GPU 曲线格式错误：" + e2));
                mcsGpu[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsSys = null;
        if (body["mode_curves_sys"] is { } mcnSys)
        {
            if (mcnSys is not JsonObject moSys) return Ok(FailObj("mode_curves_sys 必须是对象"));
            mcsSys = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moSys)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} SYS 曲线格式错误：" + e2));
                mcsSys[k] = cp;
            }
        }

        var result = st.Fan.Update(
            source: Str(body["source"]),
            curve: curve,
            curveCpu: curveCpu,
            curveGpu: curveGpu,
            curveSys: curveSys,
            bindMode: body["bind_mode"] is JsonValue bv && bv.TryGetValue<bool>(out var bb) ? bb : null,
            tempWall: Num(body["temp_wall"]),
            modeCurves: mcs,
            modeCurvesCpu: mcsCpu,
            modeCurvesGpu: mcsGpu,
            modeCurvesSys: mcsSys,
            mode: Str(body["mode"]),
            fixedMode: Str(body["fixed_mode"]),
            // 界面松手那次保存带 true：曲线立刻生效，不等 6 秒节流（拖动途中不带）
            applyNow: body["apply_now"] is JsonValue av && av.TryGetValue<bool>(out var an) && an);

        return Ok(result);
    }

    /// <summary>取某档位曲线给界面编辑（只读：不碰全局 curve、不写 EC）。</summary>
    private static ApiResponse FanModeCurve(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.Fan.EditCurve(Str(body["mode"])));
    }

    /// <summary>
    /// 解析 `[{t, d}, …]`。**严格**：任一点不是 {t,d} 数字就整体拒绝 ——
    /// 曲线形状错一个点，插值就会在那一档跳到错误的转速。
    /// </summary>
    private static bool TryCurve(JsonNode? n, out List<CurvePoint> pts, out string? error)
    {
        pts = [];
        error = null;
        if (n is null) return true;                 // 没给 = 不改这一项

        if (n is not JsonArray arr)
        {
            error = "曲线必须是 {t, d} 对象数组";
            return false;
        }

        foreach (var it in arr)
        {
            if (it is not JsonObject o || Num(o["t"]) is not { } t || Num(o["d"]) is not { } d)
            {
                error = "曲线点必须是 {t, d} 对象";
                return false;
            }
            pts.Add(new CurvePoint(t, (int)Math.Round(d, MidpointRounding.ToEven)));
        }
        return true;
    }
}
