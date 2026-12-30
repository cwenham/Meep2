using System.Text.Json.Serialization;
using Meep2.Shared;

namespace Meep2.Client;

/// <summary>The daemon API's JSON shape: camelCase, and no null properties, as the daemon and its clients read it.</summary>
[JsonSerializable(typeof(DaemonInfo))]
[JsonSerializable(typeof(ListenInfo))]
[JsonSerializable(typeof(ListenerInfo))]
[JsonSerializable(typeof(IReadOnlyList<ListenInfo>))]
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
[JsonSerializable(typeof(MachineList))]
[JsonSerializable(typeof(IReadOnlyList<MarkEffects>))]
[JsonSerializable(typeof(MachinesForgotten))]
[JsonSerializable(typeof(PipelineGraph))]
[JsonSerializable(typeof(VerbList))]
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
public sealed partial class DaemonJson : JsonSerializerContext;
