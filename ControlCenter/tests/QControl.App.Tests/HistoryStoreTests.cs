using System.IO;
using System.Text;
using QControl.Core.History;

namespace QControl.App.Tests;

public class HistoryStoreTests
{
    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "qcontrol-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static HistorySample Sample(double t) => new(t, 60, 50, 12.5, 8, 3000, 2200, 20, 5);

    [Fact]
    public void 导出_没有历史数据时如实报错且不留空文件()
    {
        var root = NewRoot();
        try
        {
            HistoryStore.Init(Path.Combine(root, "model.json"));
            var target = Path.Combine(root, "out.csv");

            var r = HistoryStore.Export(target);

            Assert.False(r.Ok);
            Assert.Contains("还没有历史数据", r.Error);
            Assert.Equal(0, r.Rows);
            Assert.False(File.Exists(target));
            Assert.False(File.Exists(target + ".tmp"));
        }
        finally
        {
            HistoryStore.Close();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void 导出_按时间区间过滤且保留表头()
    {
        var root = NewRoot();
        try
        {
            var dir = Path.Combine(root, "history");
            Directory.CreateDirectory(dir);
            var day = new DateOnly(2026, 3, 2);
            File.WriteAllText(Path.Combine(dir, HistoryCsv.FileName(day)),
                HistoryCsv.Header + "\n"
                + HistoryCsv.Format(Sample(100)) + "\n"
                + HistoryCsv.Format(Sample(200)) + "\n"
                + HistoryCsv.Format(Sample(300)) + "\n",
                new UTF8Encoding(false));
            HistoryStore.Init(Path.Combine(root, "model.json"));

            var mid = HistoryStore.Export(Path.Combine(root, "mid.csv"), from: 150, to: 250);

            Assert.True(mid.Ok);
            Assert.Equal(1, mid.Rows);
            Assert.Equal(200, mid.From);
            Assert.Equal(200, mid.To);
            var lines = File.ReadAllLines(mid.File);
            Assert.Equal(HistoryCsv.Header, lines[0]);
            Assert.Equal(HistoryCsv.Format(Sample(200)), lines[1]);
            Assert.Equal(2, lines.Length);

            var none = HistoryStore.Export(Path.Combine(root, "none.csv"), from: 400, to: 500);
            Assert.False(none.Ok);
            Assert.Contains("这个时间段里没有历史数据", none.Error);
            Assert.False(File.Exists(none.File));
            Assert.False(File.Exists(none.File + ".tmp"));
        }
        finally
        {
            HistoryStore.Close();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void 追加_旧表头档改写到续档并清理过期档且不碰无关文件()
    {
        var root = NewRoot();
        try
        {
            var dir = Path.Combine(root, "history");
            Directory.CreateDirectory(dir);
            var today = DateOnly.FromDateTime(DateTime.Now);

            // 升级前留下的八列表头当日档：不能把十列表头/数据接在后面，应另开同日续档。
            File.WriteAllText(Path.Combine(dir, HistoryCsv.FileName(today)),
                HistoryCsv.LegacyHeader + "\n" + HistoryCsv.Format(Sample(50)) + "\n",
                new UTF8Encoding(false));
            var expired = Path.Combine(dir, HistoryCsv.FileName(today.AddDays(-HistoryStore.KeepDays)));
            File.WriteAllText(expired, "old", new UTF8Encoding(false));
            var unrelated = Path.Combine(dir, "notes.csv");
            File.WriteAllText(unrelated, "keep", new UTF8Encoding(false));

            HistoryStore.Init(Path.Combine(root, "model.json"));
            HistoryStore.Close();

            Assert.True(HistoryStore.Append(Sample(1234)));
            HistoryStore.Close(); // 写句柄以 FileShare.Read 占用当日档，读完再关

            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(unrelated));

            var cont = Path.Combine(dir, HistoryCsv.ContinuationName(today));
            Assert.True(File.Exists(cont));
            var lines = File.ReadAllLines(cont, new UTF8Encoding(false));
            Assert.Equal(HistoryCsv.Header, lines[0]);
            Assert.Equal(HistoryCsv.Format(Sample(1234)), lines[1]);
            Assert.Equal(2, lines.Length);

            var stats = HistoryStore.Stats();
            Assert.Equal(2, stats.Files); // 旧表头当日档 + 续档
            Assert.Equal(today, stats.Newest);
        }
        finally
        {
            HistoryStore.Close();
            Directory.Delete(root, true);
        }
    }
}
