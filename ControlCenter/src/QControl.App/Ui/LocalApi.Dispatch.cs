using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http.Contract;

namespace QControl.App.Ui;

internal sealed partial class LocalApi
{
    // 仅接受明确列出的界面调用。后端每个会话独占一个 LocalApi，按请求顺序访问缓存。
    internal object? Dispatch(string method, JsonElement args)
    {
        T Arg<T>(int index) => args[index].Deserialize<T>(UiBridge.Options)!;
        switch (method)
        {
            case nameof(RefreshWindow):
                bool dash = Arg<bool>(0);
                var freshness = SnapshotFreshness;
                return new OutgoingWindow(StatusReply(dash, Arg<long>(1)),
                    dash ? HistoryReply(Arg<long>(2)) : null, HistoryWindowSec,
                    GuideVisible(), CrashDemoteNote, SelfHealNote, freshness?.AgeMs, freshness?.Failed ?? false);
            case nameof(KeepUiAlive): KeepUiAlive(); return true;
            case nameof(AdoptStage): return AdoptStage;
            case nameof(AdoptStep): return AdoptStep;
            case nameof(VendorEcRunning): return VendorEcRunning;
            case nameof(Observing): return Observing;
            case nameof(VendorUi): return VendorUi;
            case nameof(VendorInstallState): return VendorInstallState;
            case nameof(MachineTrusted): return MachineTrusted;
            case nameof(EcWritesAllowed): return EcWritesAllowed;
            case nameof(GuideView): return GuideView;
            case nameof(GuideMark): return GuideMark(Arg<bool>(0));
            case nameof(GuideBack): return GuideBack();
            case nameof(GuideAnswer): GuideAnswer(Arg<string>(0), Arg<string?>(1)); return true;
            case nameof(RequestObserveStop): RequestObserveStop(); return true;
            case nameof(RequestObserveExtend): RequestObserveExtend(Arg<int>(0)); return true;
            case nameof(HistoryWindowSec): return HistoryWindowSec;
            case nameof(SnapshotFreshness): return SnapshotFreshness;
            case nameof(Status): return StatusReply(Arg<bool>(0), Arg<long>(1));
            case nameof(History): return HistoryReply(Arg<long>(0));
            case nameof(FanState): return FanState();
            case nameof(Plans): return Plans();
            case nameof(Brightness): return Brightness();
            case nameof(PlanValues): return PlanValues(Arg<IEnumerable<string?>?>(0));
            case nameof(FirmwarePl): return FirmwarePl();
            case nameof(CpuPower): return CpuPower();
            case nameof(RecoverCpuChannel): return RecoverCpuChannel();
            case nameof(GpuOc): return GpuOc();
            case nameof(Settings): return Settings();
            case nameof(Vendor): return Vendor();
            case nameof(Hardware): return Hardware();
            case nameof(Odm): return Odm();
            case nameof(About): return About();
            case nameof(LogUsage): return LogUsage();
            case nameof(Guard): return Guard();
            case nameof(CrashDemoteNote): return CrashDemoteNote;
            case nameof(SelfHealNote): return SelfHealNote;
            case nameof(Capture): return Capture();
            case nameof(Update): return Update();
            case nameof(PerfPlan): return PerfPlan(Arg<string>(0));
            case nameof(GfxName): return GfxName(Arg<long>(0));
            case nameof(GfxDesc): return GfxDesc(Arg<long>(0));
            case nameof(Post): return Post(Arg<string>(0), Arg<JsonObject?>(1), Arg<bool>(2));
            case nameof(SavedStartPage): return SavedStartPage;
            case nameof(AutoOfficeOnBattery): return AutoOfficeOnBattery;
            case nameof(FollowPowerPlan): return FollowPowerPlan;
            case nameof(HwAdvOpen): return HwAdvOpen;
            case nameof(SavedBacklight): return SavedBacklight();
            case nameof(PerfModeKey): return PerfModeKey;
            case nameof(BacklightCustomOverride): return BacklightCustomOverride;
            case nameof(ExtraLightAddrs): return ExtraLightAddrs;
            case nameof(BacklightBrightnessOnly): return BacklightBrightnessOnly;
            case nameof(BacklightWritable): return BacklightWritable;
            case nameof(EffectCodes): return EffectCodes;
            case nameof(HasPerfModes): return HasPerfModes;
            case nameof(SavedModeProfile): return SavedModeProfile(Arg<string?>(0));
            case nameof(ModeAutoOff): return ModeAutoOff(Arg<string?>(0));
            case nameof(KbZoneAddrs): return KbZoneAddrs;
            case nameof(WinKeyLocked): return WinKeyLocked;
            case nameof(ModelLoadError): return ModelLoadError;
            case nameof(SavedTheme): return SavedTheme;
            case nameof(SaveTheme): SaveTheme(Arg<string>(0)); return true;
            default: throw new ArgumentException("未知界面调用", nameof(method));
        }
    }

    private (string Theme, string? Page)? _startup;
    private Task? _warmup;

    private void FinishWarmup()
    {
        _warmup?.GetAwaiter().GetResult();
        _warmup = null;
    }

    internal void PrepareWindow(string? requestedPage)
    {
        if (!UiBridge.Connected) return;
        _startup = UiBridge.InitialPreferences;
        UiBridge.InitialPreferences = null; // 切换语言重建窗口时必须重新读取设置
        if (!HasState) return;
        bool dash = (requestedPage ?? _startup?.Page ?? "dash") == "dash";
        // 与首屏构造并行填充各自的缓存。首次使用时仍检查版本、失败标记和精简帧资格。
        _warmup = Task.Run(() => { ReadWindow(dash); });
    }

    internal (string Theme, string? Page) WindowPreferences(string? themeOverride = null)
    {
        var (theme, page) = _startup ?? (SavedTheme, SavedStartPage);
        _startup = null;
        return (themeOverride ?? theme, page);
    }

    // 版本从 1 起。0 表示本次没有可用帧，不能把上次成功的快照冒充新数据。
    private long _statusVersion;
    internal sealed record StatusPacket(long Version, bool Partial, StatusDto? Frame);

    // 直接写入已发布的只读快照，只有接收端构造 StatusDto。
    internal sealed record OutgoingStatus(long Version, bool Partial, JsonObject? Frame);
    internal sealed record OutgoingWindow(OutgoingStatus Status, HistoryPacket? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, long? AgeMs, bool Failed);

    private OutgoingStatus StatusReply(bool allowPartial, long knownVersion)
    {
        var frame = PublishedStatus(allowPartial);
        if (frame is null) return new(0, LastWasPartial, null);
        if (!ReferenceEquals(frame, _lastStatusNode))
        {
            _lastStatusNode = frame;
            _lastStatusDto = null;
            _statusVersion++;
        }
        return new(_statusVersion, LastWasPartial, knownVersion == _statusVersion ? null : frame);
    }

    internal sealed record WindowPacket(StatusPacket Status, HistoryPacket? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, long? AgeMs, bool Failed);

    internal bool GuideVisible()
    {
        var guide = GuideView;
        return guide?["active"] is JsonValue av && av.TryGetValue<bool>(out var active) && active &&
               guide["phase"] is JsonValue pv && pv.TryGetValue<string>(out var phase) && phase == "observe";
    }

    // 常规刷新只往返一次，图表沿用增量协议。最小化时不调用，避免续订全量采样。
    internal readonly record struct WindowFrame(StatusDto? Status, HistoryDto? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, (long AgeMs, bool Failed)? Freshness);

    internal WindowFrame RefreshWindow(bool dash)
    {
        if (!UiBridge.Connected)
            return new(Status(dash), dash ? History() : null, HistoryWindowSec, GuideVisible(), CrashDemoteNote, SelfHealNote, SnapshotFreshness);

        FinishWarmup();
        return ReadWindow(dash);
    }

    private WindowFrame ReadWindow(bool dash)
    {
        WindowPacket packet;
        try
        {
            packet = UiBridge.Call<WindowPacket>(nameof(RefreshWindow), dash, _statusVersion,
                dash ? _lastHistVersion : -1L);
        }
        catch (JsonException)
        {
            LastWasPartial = false;
            return new(null, null, HistoryWindowSec, GuideVisible(), CrashDemoteNote, SelfHealNote, SnapshotFreshness);
        }
        return new(ApplyStatus(packet.Status), dash ? ApplyHistory(packet.History) : null,
            packet.Seconds, packet.ShowGuide, packet.CrashNote, packet.HealNote, packet.AgeMs is long age ? (age, packet.Failed) : null);
    }

    private StatusDto? RemoteStatus(bool allowPartial)
    {
        try { return ApplyStatus(UiBridge.Call<StatusPacket>(nameof(Status), allowPartial, _statusVersion)); }
        catch (JsonException) { LastWasPartial = false; return null; }
    }

    private StatusDto? ApplyStatus(StatusPacket packet)
    {
        LastWasPartial = packet.Partial;
        if (packet.Version == 0) return null;
        if (packet.Frame is not null)
        {
            _lastStatusDto = packet.Frame;
            _statusVersion = packet.Version;
        }
        return _lastStatusDto;
    }

    // ChartSnapshot 每次只从头裁剪、向尾部追加。客户端版本匹配时只发送新增点。
    // Added 为空列表代表清空曲线，为 null 代表复用原快照。
    internal sealed record HistoryPacket(long Version, int Keep, List<HistoryPointsItemDto>? Added);

    private HistoryPacket? HistoryReply(long knownVersion)
    {
        var previous = _lastHistVersion;
        var old = _lastHistory?.Points;
        if (History()?.Points is not { } points) return null;
        if (knownVersion == _lastHistVersion) return new(_lastHistVersion, 0, null);
        var delta = _lastHistVersion - previous;
        if (knownVersion == previous && old is not null && delta > 0 && delta < points.Count)
        {
            var keep = points.Count - (int)delta;
            if (keep <= old.Count && ReferenceEquals(points[0], old[^keep]))
                return new(_lastHistVersion, keep, points.GetRange(keep, (int)delta));
        }
        return new(_lastHistVersion, 0, points);
    }

    private HistoryDto? RemoteHistory()
    {
        return ApplyHistory(UiBridge.Call<HistoryPacket?>(nameof(History), _lastHistVersion));
    }

    private HistoryDto? ApplyHistory(HistoryPacket? packet)
    {
        if (packet is null) return null;
        if (packet.Added is null) return _lastHistory;
        var points = packet.Added;
        if (packet.Keep > 0)
        {
            var old = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_lastHistory?.Points);
            points = new List<HistoryPointsItemDto>(packet.Keep + packet.Added.Count);
            points.AddRange(old[^packet.Keep..]);
            points.AddRange(packet.Added);
        }
        _lastHistVersion = packet.Version;
        return _lastHistory = new HistoryDto { Points = points };
    }
}
