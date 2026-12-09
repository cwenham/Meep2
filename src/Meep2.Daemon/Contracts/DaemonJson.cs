using System.Text.Json.Serialization;

namespace Meep2.Daemon;

[JsonSerializable(typeof(DaemonInfo))]
[JsonSerializable(typeof(ListenInfo))]
[JsonSerializable(typeof(StartRequest))]
[JsonSerializable(typeof(PipelineSummary))]
[JsonSerializable(typeof(IReadOnlyList<PipelineSummary>))]
[JsonSerializable(typeof(PipelineDetail))]
[JsonSerializable(typeof(Problem))]
[JsonSerializable(typeof(Injected))]
[JsonSerializable(typeof(EditRequest))]
[JsonSerializable(typeof(ChangeResult))]
[JsonSerializable(typeof(SourceText))]
[JsonSerializable(typeof(StateDetail))]
[JsonSerializable(typeof(StateCleared))]
[JsonSerializable(typeof(PipelineGraph))]
[JsonSerializable(typeof(GraphNotice))]
[JsonSerializable(typeof(RaftStatus))]
[JsonSerializable(typeof(RaftInitRequest))]
[JsonSerializable(typeof(RaftAddRequest))]
[JsonSerializable(typeof(RaftChange))]
[JsonSerializable(typeof(RaftLeadRequest))]
[JsonSerializable(typeof(RaftNoteRequest))]
[JsonSerializable(typeof(RaftNote))]
[JsonSerializable(typeof(RaftNotes))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class DaemonJson : JsonSerializerContext;
