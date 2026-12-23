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

    // 与 WPF 构造并行读取启动偏好。只在首次读取时消费，设置页仍读取实时值。
    private Task<(string Theme, string? Page)>? _startup;
    private Task? _historyWarmup;
    internal void PrepareWindow(string? requestedPage)
    {
        if (!UiBridge.Connected) return;
        _startup = Task.Run(() => UiBridge.Call<(string, string?)>("$preferences"));
        if (!HasState) return;
        // 在首帧前并行建立反序列化元数据，不消费快照，也不改变首帧新鲜度判定。
        var preferences = _startup;
        _historyWarmup = Task.Run(async () =>
        {
            UiBridge.Options.GetTypeInfo(typeof(StatusPacket));
            var start = requestedPage ?? (await preferences.ConfigureAwait(false)).Page ?? "dash";
            // 只预取总览所需的长历史。首帧仍向后台检查版本并补齐增量。
            if (start == "dash") RemoteHistory();
        });
    }

    internal (string Theme, string? Page) WindowPreferences(string? themeOverride = null)
    {
        var task = Interlocked.Exchange(ref _startup, null);
        if (task == null) return (themeOverride ?? SavedTheme, SavedStartPage);
        var prefs = task.GetAwaiter().GetResult();
        return (themeOverride ?? prefs.Theme, prefs.Page);
    }

    // 版本从 1 起。0 表示本次没有可用帧，不能把上次成功的快照冒充新数据。
    private long _statusVersion;
    private sealed record StatusPacket(long Version, bool Partial, StatusDto? Frame);

    private StatusPacket StatusReply(bool allowPartial, long knownVersion)
    {
        var previous = _lastStatusDto;
        var frame = Status(allowPartial);
        if (frame is null) return new(0, LastWasPartial, null);
        if (!ReferenceEquals(frame, previous) || _statusVersion == 0) _statusVersion++;
        return new(_statusVersion, LastWasPartial, knownVersion == _statusVersion ? null : frame);
    }

    private StatusDto? RemoteStatus(bool allowPartial)
    {
        var packet = UiBridge.Call<StatusPacket>(nameof(Status), allowPartial, _statusVersion);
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
    private sealed record HistoryPacket(long Version, int Keep, List<HistoryPointsItemDto>? Added);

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
        var packet = UiBridge.Call<HistoryPacket?>(nameof(History), _lastHistVersion);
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
