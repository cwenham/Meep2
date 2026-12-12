using Meep2.SDK.Messages;

namespace Meep.Agents;

/// <summary>What a model answered, as a message a pipeline can read, filter or reply with.</summary>
/// <param name="Text">The whole answer.</param>
/// <param name="Model">The model that answered, such as <c>deepseek-flash</c>.</param>
/// <param name="Provider">The wire format: <c>openai</c> or <c>anthropic</c>.</param>
/// <param name="FinishReason">Why it stopped, such as <c>stop</c> or <c>length</c>, if the provider said.</param>
/// <param name="Usage">What it cost in tokens.</param>
public sealed record ModelReply(string Text, string Model, string Provider, string? FinishReason, TokenUsage Usage) : Message, IHasText;

/// <summary>One piece of a streamed answer, when Prompt was asked for deltas.</summary>
/// <param name="Text">The piece.</param>
/// <param name="AnswerId">Groups the pieces of one answer.</param>
public sealed record ModelDelta(string Text, string AnswerId) : Message;

/// <summary>One tool the model asked to call. Prompt doesn't run a tool loop yet; a pipeline can handle it.</summary>
/// <param name="CallId">The model's ID for the call.</param>
/// <param name="Name">The tool's name.</param>
/// <param name="Arguments">Its arguments as raw JSON.</param>
public sealed record ModelToolCall(string CallId, string Name, string Arguments) : Message;

/// <summary>What a call cost in tokens; cached input is part of <paramref name="Input"/> and named for the budget.</summary>
/// <param name="Input">Input tokens.</param>
/// <param name="Output">Output tokens.</param>
/// <param name="CachedInput">Input tokens served from a cache, if the provider says.</param>
public readonly record struct TokenUsage(int Input, int Output, int? CachedInput);
