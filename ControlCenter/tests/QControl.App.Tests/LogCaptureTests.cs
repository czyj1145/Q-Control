using System.IO;
using System.Text;
using QControl.App.Logging;

namespace QControl.App.Tests;

public sealed class LogCaptureTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Theory]
    [InlineData("", 0)]
    [InlineData("中\r\n\n文", 3)]
    [InlineData("中\r\n\n文\n", 3)]
    public void ExportPreservesBytesAndCountsAcrossBoundaries(string content, int count)
    {
        var a = Path.Combine(dir, "a");
        var b = Path.Combine(dir, "b");
        var target = Path.Combine(dir, "export");
        var bytes = Encoding.UTF8.GetBytes(content);
        var split = bytes.Length / 2;
        File.WriteAllBytes(a, [42, .. bytes[..split]]);
        File.WriteAllBytes(b, [.. bytes[split..], 42]);
        List<LogCapture.CaptureRange> ranges = [new(a, 1, split + 1), new(b, 0, bytes.Length - split)];
        var buffer = new byte[2];
        Assert.Equal(count, LogCapture.ProcessRanges(ranges, buffer, null).Lines);
        Assert.Equal(bytes.LongLength, LogCapture.ExportRanges(ranges, buffer, target));
        Assert.Equal(bytes, File.ReadAllBytes(target));
    }

    [Fact]
    public void TruncationLeavesExistingExportIntact()
    {
        var file = Path.Combine(dir, "source");
        var target = Path.Combine(dir, "export");
        File.WriteAllText(file, "abc");
        File.WriteAllText(target, "old");
        Assert.Throws<EndOfStreamException>(() =>
            LogCapture.ExportRanges([new(file, 0, 4)], new byte[2], target));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }
}
