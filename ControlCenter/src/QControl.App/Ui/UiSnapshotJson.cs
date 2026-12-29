using System.Text.Json.Serialization;
using QControl.App.Http.Contract;

namespace QControl.App.Ui;

// 高频快照使用预生成的元数据，避免每个新窗口都对整个状态树做反射和动态代码生成。
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(StatusDto))]
[JsonSerializable(typeof(LocalApi.OutgoingStatus))]
[JsonSerializable(typeof(LocalApi.WindowRequest))]
[JsonSerializable(typeof(LocalApi.OutgoingWindow))]
[JsonSerializable(typeof(LocalApi.WindowPacket))]
[JsonSerializable(typeof(LocalApi.StatusPacket))]
[JsonSerializable(typeof(LocalApi.HistoryPacket))]
internal partial class UiSnapshotJson : JsonSerializerContext;
