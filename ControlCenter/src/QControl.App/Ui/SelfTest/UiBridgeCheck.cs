namespace QControl.App.Ui.SelfTest;

// --ui-bridge-selftest 的子进程端。父进程不创建 AppState，任何写请求都必须被拒绝。
internal static class UiBridgeCheck
{
    internal static int Run()
    {
        using var deadline = new Timer(_ => Environment.Exit(7), null, 15000, Timeout.Infinite);
        // 模拟延迟回收期间快速重开又关闭，旧会话不得触发工作集回收。
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = Mem.MemTrim.AfterWindowAsync("stale", delay.Task);
        Mem.MemTrim.NoteUiOpen();
        Mem.MemTrim.NoteUiClosed();
        delay.SetResult();
        stale.GetAwaiter().GetResult();
        if (Mem.MemTrim.Last["why"] != null) return 14;

        // 与真实首帧同一路径；重复通知也必须能安全释放临时调度提示。
        if (!UiBridge.Call<bool>("$paint", 0L, 0L) || !UiBridge.Call<bool>("$paint", 0L, 0L)) return 16;
        using var stream = new MemoryStream();
        var channel = new UiBridge.Channel(stream);
        Parallel.For(0, 32, i => channel.Send(i, "probe", new string('x', i == 0 ? 70000 : i)));
        stream.Position = 0;
        var frames = Enumerable.Range(0, 32).Select(_ => channel.Receive()).ToArray();
        foreach (var (id, method, payload) in frames)
        {
            using var frame = payload;
            if (method != "probe" || System.Text.Json.JsonSerializer.Deserialize<string>(frame.Data.Span)
                != new string('x', id == 0 ? 70000 : id)) return 17;
        }
        var api = new LocalApi(null);
        var sample = new LocalApi.HistoryPacket(3, 1, [new() { T = 3.5, CpuT = 60, CpuUsage = 22.5, GpuUsage = 0 }]);
        var data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(sample, UiBridge.Options);
        var history = System.Text.Json.JsonSerializer.Deserialize<LocalApi.HistoryPacket>(data, UiBridge.Options);
        if (history is not { Version: 3, Keep: 1, Added: [{ T: 3.5, CpuT: 60, CpuUsage: 22.5, GpuUsage: 0, Fan: null }] }) return 12;
        var status = System.Text.Json.JsonSerializer.Deserialize(
            """{"Version":4,"Partial":false,"Frame":{"cpu":{"usage":32.5}}}""", UiSnapshotJson.Default.StatusPacket);
        if (status is not { Version: 4, Frame.Cpu.Usage: 32.5 }) return 13;
        var node = System.Text.Json.Nodes.JsonNode.Parse("""{"cpu":{"usage":32.5},"extra":42}""")!.AsObject();
        var outgoing = new LocalApi.OutgoingWindow(new(5, true, node), sample, 90, true, null, "ok", 42, false, HasUpdate: true);
        using var buffer = new MemoryStream();
        var probe = new UiBridge.Channel(buffer);
        probe.Send(1, "window", outgoing);
        buffer.Position = 0;
        using var received = probe.Receive().Data;
        var window = System.Text.Json.JsonSerializer.Deserialize<LocalApi.WindowPacket>(received.Data.Span, UiBridge.Options);
        if (window is not { Status: { Version: 5, Partial: true, Frame.Cpu.Usage: 32.5 },
            History.Version: 3, Seconds: 90, ShowGuide: true, HasUpdate: true, HealNote: "ok", AgeMs: 42, Failed: false }) return 18;
        node["fan_rpm_scale"] = 5500;
        node["ec_available"] = true;
        node["memory"] = new System.Text.Json.Nodes.JsonObject { ["percent"] = 42 };
        node["network"] = System.Text.Json.Nodes.JsonNode.Parse("""{"recv_rate":500,"sent_rate":200}""");
        node["disk_info"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"used_bytes":45,"volume_bytes":200,"serial":"fixture"}]""");
        var cache = new LocalApi(null);
        var compact = cache.EncodeStatus(node, 0, true);
        if (cache.EncodeStatus(node, compact.Version, true).Frame != null) return 19;
        var full = cache.EncodeStatus(node, compact.Version, false);
        if (full.Version == compact.Version || full.Frame is null) return 20;
        static LocalApi.StatusPacket? Decode(LocalApi.OutgoingStatus packet) =>
            System.Text.Json.JsonSerializer.Deserialize<LocalApi.StatusPacket>(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(packet, UiBridge.Options), UiBridge.Options);
        if (Decode(compact)?.Frame is not { Cpu.Usage: 32.5, FanRpmScale: 5500, EcAvailable: true, Memory.Percent: 42,
                Network: { RecvRate: 500, SentRate: 200 }, DiskInfo: [{ UsedBytes: 45, VolumeBytes: 200, Serial: null }] }
            || Decode(full)?.Frame is not { Memory.Percent: 42, DiskInfo: [{ Serial: "fixture" }] }) return 21;
        if (UiBridge.InitialPreferences == null) return 9;
        api.PrepareWindow(null);
        if (UiBridge.InitialPreferences != null) return 10;
        var (theme, page) = api.WindowPreferences();
        if (theme != api.SavedTheme || page != api.SavedStartPage) return 8;
        if (api.WindowPreferences("light").Theme != "light") return 11;
        foreach (string key in new[] { "dash", "sys", "cool" })
        {
            var frame = api.RefreshWindow(key);
            if (frame.Status != null || frame.History != null || frame.Fans != null || frame.ShowGuide ||
                frame.Freshness != api.SnapshotFreshness || frame.Seconds != api.HistoryWindowSec || frame.HealNote != api.SelfHealNote) return 15;
        }
        if (api.ReadProfileIdentity() != new LocalApi.ProfileIdentity(null,null,null)) return 23;
        var lights = api.Lighting(null);
        if (!lights.Zones.SequenceEqual(api.KbZoneAddrs) || lights.Preset.Zones.Length != lights.Zones.Length ||
            api.Lighting("game").Editing != "game" || lights.Writable != api.BacklightWritable) return 22;
        if (api.ShortcutState().FnLocked != null || api.CameraEnabled != null) return 17;
        if (AppState.PrivateWorkingSetMb() > 0 && LocalApi.BackendPrivateWorkingSet() <= 0) return 20;
        if (api.HasState || api.Status(true) != null || api.History() != null) return 3;
        if (api.Post("/api/app/quit").Ok) return 4;
        try { UiBridge.Call<bool>("UnknownOperation"); return 5; }
        catch (InvalidOperationException) { }
        Parallel.For(0, 32, i =>
        {
            if (i % 2 == 0) api.KeepUiAlive();
            else if (api.EcWritesAllowed || api.SavedModeProfile(null) != null)
                throw new InvalidDataException();
        });
        return 0;
    }
}
