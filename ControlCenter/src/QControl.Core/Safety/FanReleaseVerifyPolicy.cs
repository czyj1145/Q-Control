namespace QControl.Core.Safety;

/// <summary>风扇交回固件后的回读确认结果。</summary>
public enum FanReleaseVerify
{
    /// <summary>回读确认接管标志已清零，交回完成。</summary>
    Confirmed,

    /// <summary>回读明确显示接管标志仍立着，交回未确认，不能删除占用租约。</summary>
    NotCleared,

    /// <summary>机型档案没有这条读通道，或回读失败；按写命令结果处理，不凭空判失败。</summary>
    Unverifiable,
}

/// <summary>
/// 风扇交回后的读回确认判据 —— 纯逻辑，可单测。
///
/// <para>
/// 交回序列（`0x0206=0` + 三路 UFA=`0xFF`）发了并不等于固件真的放手：
/// 写命令成功只说明 WMI 收下了这一帧。因此交回后回读接管标志，只有明确读到 0
/// 才认为交回完成；读到非 0 时保留风扇占用租约，由恢复代理或下次启动继续交回。
/// </para>
/// <para>
/// 三路 UFA 本身是只写字段（读侧 a2 是默认曲线编号），能读回的确认证据是接管标志。
/// 档案没有这条读通道或回读异常时记为 <see cref="FanReleaseVerify.Unverifiable"/>：
/// 保留写命令的成功语义，不把"读不到"当成"没交回"，避免在没有读通道的机型上反复重试。
/// </para>
/// </summary>
public static class FanReleaseVerifyPolicy
{
    public static FanReleaseVerify Evaluate(int? controlFlag)
        => controlFlag switch
        {
            null => FanReleaseVerify.Unverifiable,
            0 => FanReleaseVerify.Confirmed,
            _ => FanReleaseVerify.NotCleared,
        };

    /// <summary>只有明确未清零才阻止收尾；确认与无法校验都沿用既有交回流程。</summary>
    public static bool ReleaseCompleted(FanReleaseVerify verify)
        => verify != FanReleaseVerify.NotCleared;
}
