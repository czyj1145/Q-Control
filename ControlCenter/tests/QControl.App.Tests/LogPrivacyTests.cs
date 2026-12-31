using QControl.App.Logging;

namespace QControl.App.Tests;

public sealed class LogPrivacyTests
{
    [Fact]
    public void CrashArgumentsKeepOnlyKnownSwitches()
    {
        Assert.Equal("--tray --ui-toast [hidden] --fixtures [hidden] [hidden]",
            CrashDump.SafeArguments(["--tray", "--ui-toast", "私人消息", "--fixtures",
                @"D:\Private Data", "--unknown=secret"]));
    }

    [Fact]
    public void HidesProfilesAndHeadersAcrossCrashReportLines()
    {
        var report = "at C:\\Users\\李 明\\src\\App.cs:42\r\n" +
                     "x-qc-token: secret\r\nAuthorization = Bearer secret\n" +
                     "at d:/USERS/O'Neil/App.log";
        var safe = LogPrivacy.Redact(report);
        Assert.Equal("at %USERPROFILE%\\src\\App.cs:42\r\n" +
                     "x-qc-token: [hidden]\r\nAuthorization = [hidden]\n" +
                     "at %USERPROFILE%/App.log", safe);
        Assert.Equal(safe, LogPrivacy.Redact(safe));
    }

    [Fact]
    public void OrdinaryMessagesAreUnchanged()
    {
        const string line = @"Authorization failed for Users group in C:\ProgramData\QControl";
        Assert.Same(line, LogPrivacy.Redact(line));
    }
}
