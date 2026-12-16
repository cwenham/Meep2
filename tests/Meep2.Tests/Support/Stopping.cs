using System.Collections.Concurrent;
using Meep2.Runtime;
using Meep2.SDK.Messages;

namespace Meep2.Tests.Support;

/// <summary>
/// Stops the pipelines tests start. One that hasn't stopped within <see cref="Wait.Limit"/> fails its test once the test
/// has finished, not as it's disposed: disposing ends a test that threw too, and an error thrown then would take the
/// place of the test's own, which is usually why the pipeline didn't stop.
/// </summary>
public static class Stopping
{
    private const string Key = "Meep2.Tests.Unstopped";

    /// <summary>Stops a pipeline and disposes it once it has stopped, or notes that it didn't.</summary>
    /// <param name="unhandled">The errors the pipeline didn't handle, to say alongside.</param>
    public static async ValueTask StopAsync(Pipeline pipeline, Task running, IEnumerable<ErrorMessage> unhandled)
    {
        pipeline.Stop();
        try
        {
            await Wait.For(running);
        }
        catch (TimeoutException) when (TestContext.Current is { } test)
        {
            var errors = unhandled.Select(e => e.ToText()).ToList();
            test.StateBag.GetOrAdd(Key, _ => new ConcurrentQueue<string>()).Enqueue(
                $"Pipeline {pipeline.Name} hadn't stopped {Wait.Limit.TotalSeconds:0} s after it was asked to."
                + (errors.Count == 0 ? "" : $" It hadn't handled: {string.Join("; ", errors)}"));
            return;
        }
        await pipeline.DisposeAsync();
    }

    /// <summary>Fails a test that passed if a pipeline it started didn't stop, and notes it beside one that failed.</summary>
    [AfterEvery(Test)]
    public static void CheckEveryPipelineStopped(TestContext context)
    {
        if (!context.StateBag.TryGetValue<ConcurrentQueue<string>>(Key, out var unstopped) || unstopped is null || unstopped.IsEmpty)
            return;
        var why = string.Join(Environment.NewLine, unstopped);
        if (context.Execution.Result?.State is TestState.Failed or TestState.Timeout or TestState.Cancelled)
        {
            context.Output.WriteLine($"After it failed: {why}");
            return;
        }
        throw new TimeoutException(why);
    }
}
