using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Hal.Sensors;

namespace QControl.App;

/// <summary>
/// 性能档 ↔ Windows 电源计划的绑定（`presets.perf.modes[档].plan`）与跟档切换。
///
/// 绑定值两种形态：GUID（<see cref="PowerPlanPick.PinnedGuid"/> 归一化成小写，直通切换，
/// 计划改名或同名多条都不挑错）；旧版名字（首次按 <see cref="PowerPlanPick.PickByName"/>
/// 解析，切成功后 <see cref="Pin"/> 把 GUID 写回配置，之后走直通）。
/// 出厂配置只能写通用计划名（各机型原厂计划 GUID 不同），所以由每台机器首次切档时自己钉住。
///
/// 界面按钮、FN 热键、自动切档三条路都只调 <see cref="Follow"/>，口径只有一份。
/// </summary>
internal static class ModePlanBind
{
    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>档位键（与 `presets.perf.modes` 的键一致）。</summary>
    public static bool IsModeKey(string? key) => key is "office" or "game" or "beast";

    /// <summary>读出某档的绑定值（去首尾空白）；没配或不是字符串返回 null。</summary>
    public static string? BindingOf(ModelStore model, string modeKey)
        => Str(model.Get("perf", "modes", modeKey, "plan"))?.Trim();

    /// <summary>
    /// 切到该档绑定的电源计划。名字绑定解析并切换成功后把 GUID 写回配置。
    /// 返回 <c>PowerPlans.SetActive</c> 的回包；没配绑定返回 ok=true，解析不到返回
    /// <c>{ok:false, missing:true, error}</c>。失败只记日志，不抛异常。
    /// </summary>
    public static JsonObject Follow(ModelStore model, string modeKey)
    {
        var binding = BindingOf(model, modeKey);
        if (string.IsNullOrEmpty(binding)) return new JsonObject { ["ok"] = true };

        var pinned = PowerPlanPick.PinnedGuid(binding);
        string? guid = pinned;
        if (guid is null)
        {
            var plans = PowerPlans.List();
            var active = Str(plans["active"]);
            var candidates = (plans["plans"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(p => (Guid: Str(p["guid"]), Name: Str(p["name"]))).ToList();
            // 同名多条由 PickByName 定：正在用的 > 系统自带 > 第一条（与手动点按钮同一口径）。
            guid = PowerPlans.PickByName(candidates, binding, active, out var matches);
            if (guid is null)
            {
                Console.Error.WriteLine(Loc.T($"[perf] 没找到名为「{binding}」的电源计划，跳过切换"));
                return new JsonObject { ["ok"] = false, ["missing"] = true, ["error"] = Loc.T("没找到同名电源计划") };
            }
            if (matches > 1)
                Console.WriteLine(Loc.T($"[perf] 有 {matches} 个同名「{binding}」电源计划，用 {guid}")
                                  + $"（{(guid == active ? "正在用的那条" : PowerPlans.IsStock(guid) ? "系统自带的那条" : "列表里第一条")}）");
        }

        var r = PowerPlans.SetActive(guid);
        if (r["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && ok)
        {
            if (pinned is null) Pin(model, modeKey, guid);
        }
        else
            Console.Error.WriteLine(Loc.T($"[perf] 电源计划切到「{binding}」失败：")
                                    + (Str(r["error"]) ?? r.ToJsonString()));
        return r;
    }

    /// <summary>把解析出的 GUID 写回该档绑定；已钉过、非法档位或非法 GUID 时不写盘。</summary>
    public static void Pin(ModelStore model, string modeKey, string? guid)
    {
        var pinned = PowerPlanPick.PinnedGuid(guid);
        if (!IsModeKey(modeKey) || pinned is null || PowerPlanPick.PinnedGuid(BindingOf(model, modeKey)) is not null) return;

        var r = model.Set(["perf", "modes", modeKey, "plan"], JsonValue.Create(pinned));
        if (!r.Ok) Console.Error.WriteLine(Loc.T($"[perf] 电源计划绑定改写 GUID 失败：{r.Error}"));
    }
}
