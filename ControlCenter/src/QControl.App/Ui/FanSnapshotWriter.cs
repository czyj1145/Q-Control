using System.Text.Json;
using System.Text.Json.Serialization;
using QControl.Core.FanCurve;

namespace QControl.App.Ui;

/// <summary>管道接收端沿用 FanCurveStateDto。保留 CPU 兼容字段，但不再构造第二份点列。</summary>
internal sealed class FanSnapshotWriter : JsonConverter<FanCurveSnapshot>
{
    public override FanCurveSnapshot Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        => throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, FanCurveSnapshot state, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, value) in state.Fields)
        {
            writer.WritePropertyName(name);
            if (value == null) writer.WriteNullValue();
            else value.WriteTo(writer, options);
        }
        Curve(writer, "curve", state.Cpu);
        Curve(writer, "curve_cpu", state.Cpu);
        Curve(writer, "curve_gpu", state.Gpu);
        Curve(writer, "curve_sys", state.Sys);
        Modes(writer, "mode_curves", state.ModesCpu);
        Modes(writer, "mode_curves_cpu", state.ModesCpu);
        Modes(writer, "mode_curves_gpu", state.ModesGpu);
        Modes(writer, "mode_curves_sys", state.ModesSys);
        writer.WriteEndObject();
    }

    private static void Modes(Utf8JsonWriter writer, string name, Dictionary<string, List<CurvePoint>> modes)
    {
        writer.WriteStartObject(name);
        foreach (var (key, points) in modes) Curve(writer, key, points);
        writer.WriteEndObject();
    }

    private static void Curve(Utf8JsonWriter writer, string name, List<CurvePoint> points)
    {
        writer.WriteStartArray(name);
        foreach (var point in points)
        {
            writer.WriteStartObject();
            writer.WriteNumber("t"u8, point.T);
            writer.WriteNumber("d"u8, point.D);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}
