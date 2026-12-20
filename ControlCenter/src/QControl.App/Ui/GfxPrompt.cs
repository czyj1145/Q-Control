using System.Windows;

namespace QControl.App.Ui;

/// <summary>
/// 显卡模式**写入前**的那一个确认框（性能页点档位卡就到这里）。
///
/// 为什么单拎出来：`--ui-dialog gfx-*` 要拍**同一份文案** —— 截图专用的副本迟早走散
/// （同 <see cref="VendorPrompt"/> 的做法）。
///
/// 两类机型共用正文与「写入 EC」按钮（判定见 <see cref="GfxModePolicy"/>），只在末尾分叉：
///   · **已验证机型**：档案里的档位就是证据 ⇒ 只问「要不要切」，**不带免责声明**、不勾选
///     （2026-12-02 用户指出：档位都确认过了，底下还挂一段「风险由你承担」是重复表态）；
///   · **未适配机型**：三档是摆出来试的，第一次写必须**勾选确认**，并且要写明后果。
///     这台机器认过一次、写成功后就记进备忘，之后不再拦（见 <see cref="GfxModeMemo"/>）。
///     固件到底认不认只能重启后看 —— 写后回读 `0x0203` 读到的是上次开机的 SAPD，不能当证据。
///
/// 排版口径（卡片正文 440 − 20×2 = 400px，一行 ~30 个汉字）：
///   · 正文只回答"这次要做什么"：写入 / 生效 / 当下，一行一件事；
///   · 档位各自的取舍**不在这屏重复**（性能页的三张卡片上已经写了）；
///   · 未适配风险走 <see cref="UiDialog.Warning"/> 的淡底警告块 + 免责声明 + 勾选门 ——
///     混在灰字里的一段警告没人读，点两下就过去了。
///
/// ⚠️ 未适配机型的三档来自广达 0x0203 的通用枚举，不代表这台机器实际支持：
///    这台到底有哪几档，只有原厂控制中心说了算，切到原厂没有的档位固件可能直接黑屏
///    （要进 BIOS / 刷 BIOS 才救得回来）。这一条必须写在**点下去之前**，而不是写进 README。
///    文案口径：面向用户用书面语（「尚未验证」「依据……提供」「知悉风险」），不用口语。
/// </summary>
internal static class GfxPrompt
{
    // **只给未适配机型用**：硬件更改的定性 + 责任归属。已验证机型不带这一条
    // （2026-12-02）—— 那类机器的档位是档案作者确认过的，再让用户"自行承担风险"
    // 等于把已经背过的书再背一遍；同一台机器切系统模式也没有这一句。
    private static string Disclaimer =>
        Loc.T("显卡模式设置属于对硬件配置的更改。是否继续由你自行判断，相应风险由你承担。");

    /// <param name="name">目标档位的中文名。</param>
    /// <param name="currentName">当前档位的中文名（null = EC 没读到）。</param>
    /// <param name="verified">机型档案是否验证过（`Device.verified`）。采集草案虽然在本机生成，
    ///     但 verified 恒为 false —— 别把"还没验证"说成"没在本机标定过"。</param>
    /// <param name="deviceName">机型名，用来点明"是哪台机器的档案还没验证"。</param>
    /// <param name="acknowledged">这台机器上用户是否已经勾选承认过（备忘里的 ack）。</param>
    public static Task<bool> ConfirmAsync(
        FrameworkElement ctx, string name, string? currentName,
        bool verified, string? deviceName, bool acknowledged)
    {
        var ask = Loc.T($"本次操作将把显卡模式切换为「{name}」\n")
                  // 档位名来自机型档案，可能是中文原文；拼在 Loc.T 外面就漏翻（英文界面会冒出中文）。
                  + (string.IsNullOrWhiteSpace(currentName) ? Loc.T("当前模式未知") : Loc.T("当前模式：") + Loc.T(currentName))
                  + "\n\n"
                  + Loc.T("· 写入：向 EC 的 0xFB00（GFXT）写入该模式\n")
                  + Loc.T("· 生效：需重启计算机，由固件于下次启动时应用（与原厂一致）\n")
                  + Loc.T("· 当前：显示输出暂不变化，此为正常现象");

        // 已验证机型：只问这一次，尾巴上什么都不挂。
        if (verified) return UiDialog.ConfirmAsync(ctx, Loc.T("切换显卡模式"), ask, Loc.T("写入 EC"), Loc.T("取消"));

        // ---- 未适配机型 ----
        // 档位枚举（1/2/3）是广达 0x0203 的固定取值，不会猜错；猜不出来的只有"这台有没有这一档"。
        var warns = new List<UiDialog.Warning>
        {
            new(Loc.T("未适配机型 · 仅切换原厂提供的模式"),
                (string.IsNullOrWhiteSpace(deviceName) ? Loc.T("本机") : $"「{deviceName}」")
                + Loc.T("的机型档案尚未验证。所列三种模式依据广达固件通用枚举提供，")
                + Loc.T("并非本机已确认支持的模式。\n")
                + Loc.T("请仅切换原厂控制中心中提供的模式；若切到未提供的模式，")
                + Loc.T("固件可能无法识别，导致开机黑屏，需进入 BIOS 或重新刷写固件方可恢复。")),
        };

        // 勾选门按**机器**记一次：勾过并且写成功过，这台以后就不再问（见 GfxModeMemo.Acknowledge）。
        var check = acknowledged
            ? null
            : Loc.T($"我已确认原厂控制中心提供「{name}」这一模式，并知悉切换可能带来的风险");

        return UiDialog.ConfirmAsync(ctx, Loc.T("切换显卡模式"), ask, Loc.T("写入 EC"), Loc.T("取消"),
            warnings: warns, disclaimer: Disclaimer, requireCheck: check);
    }
}
