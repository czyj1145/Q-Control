namespace QControl.Core.Power;

public readonly record struct CpuConfigPowerPolicy(bool Requested, bool? AcPlugged)
{
    public bool Enabled => IsEnabledForPlatform(true, Requested, AcPlugged);

    public static bool IsEnabledForPlatform(bool isAmd, bool requested, bool? acPlugged)
        => requested && (!isAmd || acPlugged == true);

    public bool CanEdit => Requested;

    public bool ShouldApply(bool isActive) => Enabled && isActive;

    public string? BlockReason => AcPlugged switch
    {
        true => null,
        false => Requested
            ? "电池供电：已暂停应用，可继续编辑并保存三套配置；接入交流电后恢复原开关状态并应用当前选中配置。"
            : "电池供电：CPU 配置保持关闭，接入交流电后可启用调校。",
        null => Requested
            ? "供电状态尚未确认：已暂停应用，可继续编辑并保存配置；确认接入交流电后恢复原开关状态。"
            : "供电状态尚未确认：CPU 配置保持关闭，确认接入交流电后可启用调校。",
    };
}
