using QControl.App.Http;

namespace QControl.App;

internal static partial class PostHandlers
{
    /// <summary>POST /api/automation：整份替换自动化配置（校验后写 presets.perf.automation，不碰硬件）。</summary>
    private static ApiResponse AutomationSet(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var r = st.SetAutomationConfig(body);
        if (r["ok"]?.GetValue<bool>() == true) return Ok(r);
        return BadRequest(Str(r["error"]) ?? "自动化配置无效");
    }
}
