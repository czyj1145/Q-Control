namespace QControl.App.Ui.SelfTest;

// --ui-bridge-selftest 的子进程端。父进程不创建 AppState，任何写请求都必须被拒绝。
internal static class UiBridgeCheck
{
    internal static int Run()
    {
        using var deadline = new Timer(_ => Environment.Exit(7), null, 15000, Timeout.Infinite);
        var api = new LocalApi(null);
        api.PrepareWindow(null);
        var (theme, page) = api.WindowPreferences();
        if (theme != api.SavedTheme || page != api.SavedStartPage) return 8;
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
