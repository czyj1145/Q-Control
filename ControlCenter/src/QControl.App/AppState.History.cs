using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using QControl.App.Http.Contract;

namespace QControl.App;

public sealed partial class AppState
{
    private readonly object _histLock = new();
    private readonly List<HistPoint> _history = new();
    private long _histVersion;
    public long HistoryVersion => Interlocked.Read(ref _histVersion);

    // 8 个读数共用一个有效位图，避免每个 double? 单独占用对齐空间。
    private readonly struct HistPoint
    {
        private readonly byte _present;
        private readonly double _cpuT, _gpuT, _cpuP, _gpuP, _fan, _fan2, _cpuUsage, _gpuUsage;

        public HistPoint(double T, double? CpuT, double? GpuT, double? CpuP, double? GpuP,
            double? Fan, double? Fan2, double? CpuUsage, double? GpuUsage)
        {
            this.T = T;
            byte present = 0;
            _cpuT = Store(CpuT, 0);
            _gpuT = Store(GpuT, 1);
            _cpuP = Store(CpuP, 2);
            _gpuP = Store(GpuP, 3);
            _fan = Store(Fan, 4);
            _fan2 = Store(Fan2, 5);
            _cpuUsage = Store(CpuUsage, 6);
            _gpuUsage = Store(GpuUsage, 7);
            _present = present;

            double Store(double? value, int bit)
            {
                if (value.HasValue) present |= (byte)(1 << bit);
                return value.GetValueOrDefault();
            }
        }

        private double? Read(double value, int bit) => (_present & (1 << bit)) != 0 ? value : null;

        [JsonIgnore] public double T { get; }
        [JsonPropertyName("cpu_t")] public double? CpuT => Read(_cpuT, 0);
        [JsonPropertyName("gpu_t")] public double? GpuT => Read(_gpuT, 1);
        [JsonPropertyName("cpu_p")] public double? CpuP => Read(_cpuP, 2);
        [JsonPropertyName("gpu_p")] public double? GpuP => Read(_gpuP, 3);
        [JsonPropertyName("fan")] public double? Fan => Read(_fan, 4);
        [JsonPropertyName("fan2")] public double? Fan2 => Read(_fan2, 5);
        [JsonPropertyName("cpu_usage")] public double? CpuUsage => Read(_cpuUsage, 6);
        [JsonPropertyName("gpu_usage")] public double? GpuUsage => Read(_gpuUsage, 7);

        [JsonPropertyName("t"), JsonPropertyOrder(-1)]
        public double Timestamp => Math.Round(T, 3);

        private static long? Integer(double? n) =>
            n is double v ? (long)Math.Round(v, MidpointRounding.AwayFromZero) : null;

        public HistoryPointsItemDto ToChart() => new()
        {
            T = Timestamp, CpuT = Integer(CpuT), GpuT = Integer(GpuT),
            CpuP = CpuP, GpuP = GpuP, Fan = Integer(Fan), Fan2 = Integer(Fan2),
            CpuUsage = CpuUsage, GpuUsage = GpuUsage,
        };
    }

    // 每次追加只从头裁剪。用版本差定位重叠区，墙钟回拨或时间戳重复也不影响复用。
    internal (long Version, int Keep, List<HistoryPointsItemDto>? Added) ChartChanges(long known)
    {
        lock (_histLock)
        {
            if (known == _histVersion) return (_histVersion, 0, null);
            var delta = _histVersion - known;
            var keep = known >= 0 && delta > 0 && delta < _history.Count ? _history.Count - (int)delta : 0;
            var added = new List<HistoryPointsItemDto>(_history.Count - keep);
            for (int i = keep; i < _history.Count; i++) added.Add(_history[i].ToChart());
            return (_histVersion, keep, added);
        }
    }

    internal HistoryDto ChartSnapshot(ref long version, HistoryDto? previous)
    {
        lock (_histLock)
        {
            var delta = _histVersion - version;
            if (delta == 0 && previous is not null) return previous;
            var points = new List<HistoryPointsItemDto>(_history.Count);
            if (previous?.Points is { } old && delta > 0 && delta < _history.Count)
            {
                var keep = _history.Count - (int)delta;
                if (keep <= old.Count)
                    points.AddRange(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(old)[^keep..]);
            }
            for (var i = points.Count; i < _history.Count; i++)
                points.Add(_history[i].ToChart());
            version = _histVersion;
            return new HistoryDto { Points = points };
        }
    }

    // 锁内只复制值类型，避免 HTTP 编码阻塞采样。仅序列化有效区间，保留缺失读数的 null。
    // 字节结果按版本缓存（见 SerialCache.ForVersion）：版本没变（同一拍里多个请求）就复用。
    private readonly Http.SerialCache _historyBytesCache = new();

    internal byte[] HistoryBytes(JsonSerializerOptions options)
        => _historyBytesCache.ForVersion(HistoryVersion, () => BuildHistoryBytes(options));

    private byte[] BuildHistoryBytes(JsonSerializerOptions options)
    {
        HistPoint[] buffer;
        int count;
        lock (_histLock)
        {
            count = _history.Count;
            buffer = ArrayPool<HistPoint>.Shared.Rent(count);
            _history.CopyTo(buffer);
        }
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(new { points = new ArraySegment<HistPoint>(buffer, 0, count) }, options);
        }
        finally { ArrayPool<HistPoint>.Shared.Return(buffer); }
    }
}
