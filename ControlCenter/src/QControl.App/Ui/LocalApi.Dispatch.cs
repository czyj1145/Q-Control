using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using QControl.App.Http.Contract;
using QControl.Core.FanCurve;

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
            case nameof(FanState):
                // 窗口端才需要 DTO。让点列直接进管道，保留独立调用，单次读取失败不影响状态帧。
                try { return _state?.Fan.CaptureState(); }
                catch { return null; }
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
            case nameof(ReadProfileIdentity): return ReadProfileIdentity();
            case nameof(Odm): return Odm();
            case nameof(About): return About();
            case nameof(LogUsage): return LogUsage();
            case nameof(Guard): return Guard();
            case nameof(Automation): return Automation();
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
            case nameof(FollowCpuConfig): return FollowCpuConfig;
            case nameof(HwAdvOpen): return HwAdvOpen;
            case nameof(Lighting): return Lighting(Arg<string?>(0));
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
            case nameof(ShortcutState): return ShortcutState();
            case nameof(ToggleCamera): return ToggleCamera();
            case nameof(CameraEnabled): return CameraEnabled;
            case nameof(BackendPrivateWorkingSet): return _state?.BackendWorkingSetMb() ?? AppState.PrivateWorkingSetMb();
            case nameof(ModelLoadError): return ModelLoadError;
            case nameof(SavedAccent): return SavedAccent;
            case nameof(SavedRounded): return SavedRounded;
            case nameof(SavedTheme): return SavedTheme;
            case nameof(WallpaperFile): return WallpaperFile;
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
        var page = requestedPage ?? _startup?.Page ?? "dash";
        // 与首屏构造并行填充各自的缓存。首次使用时仍检查版本、失败标记和精简帧资格。
        _warmup = Task.Run(() => { ReadWindow(page); });
    }

    internal string SavedAccent => UiBridge.Connected ? UiBridge.Call<string>(nameof(SavedAccent)) :
        _state?.Model.Get("ui", "accent")?.ToString() ?? "default";

    internal bool SavedRounded => UiBridge.Connected ? UiBridge.Call<bool>(nameof(SavedRounded)) :
        _state?.Model.Get("ui", "rounded") is JsonValue value && value.TryGetValue<bool>(out var rounded) && rounded;

    /// <summary>
    /// 当前背景图完整路径（null = 没设置 / 文件已不在）。MainWindow 开窗与设置页
    /// 导入后各调一次 <c>ApplyWallpaper</c>，按它铺底图。
    /// </summary>
    internal string? WallpaperFile
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(WallpaperFile)) :
           _state?.WallpaperFile;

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
    [JsonConverter(typeof(StatusWriter))]
    internal sealed record OutgoingStatus(long Version, bool Partial, JsonObject? Frame, bool Dashboard = false);

    // 总览只消费卡片、曲线量程和顶栏告警。直接写原节点，避免为筛选字段复制树。
    internal sealed class StatusWriter : JsonConverter<OutgoingStatus>
    {
        private static readonly string[] Fields = ["cpu", "gpu", "ec", "ec_available", "fan_rpm_scale", "env", "device",
            "memory", "battery", "hwmon", "network", "perf", "fan_oem_max", "pch", "system", "ts", "ec_writes"];

        public override OutgoingStatus Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, OutgoingStatus value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("Version", value.Version);
            writer.WriteBoolean("Partial", value.Partial);
            writer.WritePropertyName("Frame");
            if (value.Frame is not { } frame) writer.WriteNullValue();
            else if (!value.Dashboard) frame.WriteTo(writer, options);
            else
            {
                writer.WriteStartObject();
                foreach (var field in Fields)
                {
                    if (frame[field] is not { } node) continue;
                    writer.WritePropertyName(field);
                    node.WriteTo(writer, options);
                }
                // 总览只需容量，不随每一帧转发磁盘型号、序列号与 SMART 明细。
                if (frame["disk_info"] is JsonArray drives)
                {
                    writer.WriteStartArray("disk_info");
                    foreach (var drive in drives)
                    {
                        if (drive?["used_bytes"] is not {} used || drive["volume_bytes"] is not {} total) continue;
                        writer.WriteStartObject();
                        writer.WritePropertyName("used_bytes");
                        used.WriteTo(writer,options);
                        writer.WritePropertyName("volume_bytes");
                        total.WriteTo(writer,options);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
    }

    internal readonly record struct WindowRequest(bool Dash, long StatusVersion, long HistoryVersion, bool SystemPage);

    internal OutgoingWindow WindowReply(WindowRequest request)
    {
        var freshness = SnapshotFreshness;
        var status = StatusReply(request.Dash, request.StatusVersion, dashboard: request.Dash);
        // 同版回包会省略 Frame，用本会话刚校验过的节点判断资格。失败帧不能沿用上次的读数。
        var fans = WantsFanReadings(request, status, _lastStatusNode) ? ReadFanReadings() : null;
        return new(status,
            request.Dash ? HistoryReply(request.HistoryVersion) : null, HistoryWindowSec,
            GuideVisible(), CrashDemoteNote, SelfHealNote, freshness?.AgeMs, freshness?.Failed ?? false,
            Updates.UpdateChecker.Instance.HasUpdate, fans);
    }

    internal static bool WantsFanReadings(WindowRequest request, OutgoingStatus status, JsonObject? node) =>
        (request.Dash || request.SystemPage) && status.Version != 0 &&
        node?["device"] is JsonObject device && device["machine_trusted"]?.GetValueKind() == JsonValueKind.True &&
        device["caps"] is JsonObject caps && caps["ec_read"]?.GetValueKind() == JsonValueKind.True;

    private FanReadings? ReadFanReadings()
    {
        try { return _state?.Fan.Readings(); }
        catch { return null; } // 和 FanState 一样，局部缺测不应丢掉整帧。
    }

    internal sealed record OutgoingWindow(OutgoingStatus Status, HistoryPacket? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, long? AgeMs, bool Failed, bool HasUpdate = false,
        FanReadings? Fans = null);

    private bool _dashboardFrame;

    private OutgoingStatus StatusReply(bool allowPartial, long knownVersion, bool dashboard = false)
    {
        var frame = PublishedStatus(allowPartial);
        if (frame is null) return new(0, LastWasPartial, null);
        return EncodeStatus(frame, knownVersion, dashboard);
    }

    internal OutgoingStatus EncodeStatus(JsonObject frame, long knownVersion, bool dashboard)
    {
        // 切页可能发生在同一采样周期。完整页绝不能复用总览的精简内容。
        if (!ReferenceEquals(frame, _lastStatusNode) || _dashboardFrame != dashboard)
        {
            _dashboardFrame = dashboard;
            _lastStatusNode = frame;
            _lastStatusDto = null;
            _statusVersion++;
        }
        return new(_statusVersion, LastWasPartial, knownVersion == _statusVersion ? null : frame, dashboard);
    }

    // 只在独立界面进程中请求后台采样，避免同一进程被重复统计。
    internal static double BackendPrivateWorkingSet() =>
        UiBridge.Connected ? UiBridge.Call<double>(nameof(BackendPrivateWorkingSet)) : -1;

    internal sealed record WindowPacket(StatusPacket Status, HistoryPacket? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, long? AgeMs, bool Failed, bool HasUpdate = false,
        FanReadings? Fans = null);

    internal bool GuideVisible()
    {
        var guide = GuideView;
        return guide?["active"] is JsonValue av && av.TryGetValue<bool>(out var active) && active &&
               guide["phase"] is JsonValue pv && pv.TryGetValue<string>(out var phase) && phase == "observe";
    }

    // 常规刷新只往返一次，图表沿用增量协议。最小化时不调用，避免续订全量采样。
    internal readonly record struct WindowFrame(StatusDto? Status, HistoryDto? History, int Seconds,
        bool ShowGuide, string? CrashNote, string HealNote, (long AgeMs, bool Failed)? Freshness, bool HasUpdate = false,
        FanReadings? Fans = null)
    {
        // 沿用页面已有的显示逻辑，曲线编辑器和按钮操作仍单独查询完整状态。
        internal FanCurveStateDto? DisplayFans() => Fans is { } fan ? new FanCurveStateDto
        {
            Running = fan.Running, Enabled = fan.Enabled, Mode = fan.Mode, EcHurricane = fan.EcHurricane,
            AppliedDutyCpu = fan.AppliedDutyCpu, AppliedDutyGpu = fan.AppliedDutyGpu, AppliedDutySys = fan.AppliedDutySys,
            Protecting = fan.Protecting, MinDuty = fan.MinDuty, Hysteresis = fan.Hysteresis,
            TempWall = fan.TempWall, MinInterval = fan.MinInterval
        } : null;
    }

    private static bool ShowsFanReadings(string? page, StatusDto? status) =>
        (page is "dash" or "sys") && status?.Device is { MachineTrusted: true, Caps.EcRead: true };

    internal WindowFrame RefreshWindow(string? page)
    {
        if (!UiBridge.Connected)
        {
            bool dash = page == "dash";
            var status = Status(dash);
            var fans = ShowsFanReadings(page, status) ? ReadFanReadings() : null;
            return new(status, dash ? History() : null, HistoryWindowSec, GuideVisible(), CrashDemoteNote,
                SelfHealNote, SnapshotFreshness, Updates.UpdateChecker.Instance.HasUpdate, fans);
        }

        FinishWarmup();
        return ReadWindow(page);
    }

    private WindowFrame ReadWindow(string? page)
    {
        bool dash = page == "dash";
        WindowPacket packet;
        try
        {
            packet = UiBridge.Request<WindowPacket>(nameof(RefreshWindow),
                new WindowRequest(dash, _statusVersion, dash ? _lastHistVersion : -1L, page == "sys"));
        }
        catch (JsonException)
        {
            LastWasPartial = false;
            return new(null, null, HistoryWindowSec, GuideVisible(), CrashDemoteNote, SelfHealNote, SnapshotFreshness);
        }
        return ApplyWindow(page, packet);
    }

    internal WindowFrame ApplyWindow(string? page, WindowPacket packet)
    {
        var status = ApplyStatus(packet.Status);
        return new(status, page == "dash" ? ApplyHistory(packet.History) : null,
            packet.Seconds, packet.ShowGuide, packet.CrashNote, packet.HealNote,
            packet.AgeMs is long age ? (age, packet.Failed) : null, packet.HasUpdate,
            ShowsFanReadings(page, status) ? packet.Fans : null);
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
        if (_state is null) return null;
        var changes = _state.ChartChanges(knownVersion == _lastHistVersion ? knownVersion : -1);
        _lastHistVersion = changes.Version;
        return new(changes.Version, changes.Keep, changes.Added);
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
