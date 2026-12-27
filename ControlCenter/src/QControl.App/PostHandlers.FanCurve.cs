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

        if (!TryModeCurves(body["mode_curves"], "mode_curves", "", out var mcs, out var mcsErr))
            return Ok(FailObj(mcsErr!));

        if (!TryModeCurves(body["mode_curves_cpu"], "mode_curves_cpu", "CPU ", out var mcsCpu, out var mcsCpuErr))
            return Ok(FailObj(mcsCpuErr!));

        if (!TryModeCurves(body["mode_curves_gpu"], "mode_curves_gpu", "GPU ", out var mcsGpu, out var mcsGpuErr))
            return Ok(FailObj(mcsGpuErr!));

        if (!TryModeCurves(body["mode_curves_sys"], "mode_curves_sys", "SYS ", out var mcsSys, out var mcsSysErr))
            return Ok(FailObj(mcsSysErr!));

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
    /// 解析一组按档位名分组的曲线（`mode_curves*`）。键不存在 = 不改这一项；
    /// `label` 只用于错误文案区分 CPU / GPU / SYS（空串 = 键盘默认那一组）。
    /// </summary>
    private static bool TryModeCurves(JsonNode? n, string key, string label,
        out Dictionary<string, IReadOnlyList<CurvePoint>>? curves, out string? error)
    {
        curves = null;
        error = null;
        if (n is null) return true;
        if (n is not JsonObject obj)
        {
            error = $"{key} 必须是对象";
            return false;
        }

        curves = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!TryCurve(v, out var pts, out var e))
            {
                error = $"{k} {label}曲线格式错误：{e}";
                return false;
            }
            curves[k] = pts;
        }
        return true;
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
