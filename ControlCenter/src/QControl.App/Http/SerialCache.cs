using System.Text.Json;
using System.Text.Json.Nodes;

namespace QControl.App.Http;

/// <summary>
/// HTTP 只读端点的序列化缓存：同一帧 / 同一版本被多个轮询方拉取时，只编码一次字节。
///
/// 本质：`/api/status` 的帧每秒才换一次，`/api/history` 的版本每拍才前进一次，
/// 但每个请求都各自把同一棵树（全量帧 20~60 KB）重新序列化一遍 —— 开着界面 +
/// 一个外部脚本轮询就是每秒两三次白编。字节结果不可变，按"帧引用 / 版本号"
/// 缓存即可安全复用：帧树按约定只读（<c>CachedFullStatus</c> 注释），HistPoint
/// 结构体数组只进不改，序列化产物跨请求共享没有一致性风险。
/// </summary>
internal sealed class SerialCache
{
    private readonly object _gate = new();
    private JsonObject? _frame;
    private byte[]? _frameBytes;
    private long _version;
    private bool _hasVersion;
    private byte[]? _versionBytes;

    /// <summary>按帧引用缓存（/api/status）：同一棵帧树只序列化一次。</summary>
    public byte[] ForFrame(JsonObject frame, JsonSerializerOptions options)
    {
        lock (_gate)
        {
            if (_frameBytes is not null && ReferenceEquals(frame, _frame)) return _frameBytes;
            _frameBytes = JsonSerializer.SerializeToUtf8Bytes(frame, options);
            _frame = frame;
            return _frameBytes;
        }
    }

    /// <summary>按版本号缓存（/api/history）：版本没变就没有新数据，字节直接复用。</summary>
    public byte[] ForVersion(long version, Func<byte[]> build)
    {
        lock (_gate)
        {
            if (_hasVersion && version == _version) return _versionBytes!;
            _versionBytes = build();
            _version = version;
            _hasVersion = true;
            return _versionBytes;
        }
    }
}
