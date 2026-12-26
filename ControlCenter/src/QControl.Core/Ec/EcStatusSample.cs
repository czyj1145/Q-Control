using System.Text.Json.Nodes;

namespace QControl.Core.Ec;

/// <summary>独立于可变的 API 帧。常规读数只存整数，异常字段保留原 JSON 类型。</summary>
public sealed class EcStatusSample
{
    private readonly record struct Field(string Key, uint? Value, JsonNode? Extra);
    private readonly Field[] _fields;
    private readonly double _at;

    public EcStatusSample(JsonObject frame, double at)
    {
        _at = at;
        _fields = new Field[frame.Count];
        int i = 0;
        foreach (var (key, node) in frame)
        {
            _fields[i++] = node is JsonValue v && v.TryGetValue<uint>(out var n)
                ? new(key, n, null)
                : new(key, null, node?.DeepClone());
        }
    }

    /// <summary>
    /// 样本是否还在有效期内。调用方传的是墙钟秒（`EcHal.Now()`），NTP 校正 / 手动改时间
    /// 都可能让 <paramref name="now"/> 小于采样时刻；负年龄不能当成"新鲜"，否则风扇曲线
    /// 会一直拿回拨前的旧温度算占空比。
    /// </summary>
    public bool IsFresh(double now, TimeSpan limit)
    {
        var age = now - _at;
        return age >= 0 && age <= limit.TotalSeconds;
    }

    public uint? Reading(string key)
    {
        foreach (var field in _fields)
            if (field.Key == key) return field.Value;
        return null;
    }

    public JsonObject ToJson()
    {
        var frame = new JsonObject();
        foreach (var field in _fields)
            frame[field.Key] = field.Extra?.DeepClone() ?? JsonValue.Create(field.Value);
        return frame;
    }
}
