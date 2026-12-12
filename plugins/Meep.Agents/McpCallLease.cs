using System.Net;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep.Agents;

/// <summary>A <c>tools/call</c> waiting for the pipeline's answer, and the HTTP response that will carry it.</summary>
/// <remarks>
/// The lease owns the JSON-RPC envelope. <see cref="IReplyLease.ReplyAsync"/> writes a result whose <c>isError</c> is
/// true for a status of 400 or over, so <c>Send error-status=403</c> works without another verb. A call nothing answers
/// gets a <c>-32000</c> error when the last message carrying it leaves the pipeline, and a second answer throws so
/// <c>Send</c> reports it as an error rather than letting it escape.
/// </remarks>
internal sealed class McpCallLease(HttpListenerContext http, string callId, ModuleContext context) : Lease, IReplyLease
{
    private int _answered;

    /// <summary>Writes the pipeline's answer, once.</summary>
    public async Task ReplyAsync(Message message, string? text, int status, string? contentType, CancellationToken cancellationToken)
    {
        _ = contentType; // MCP results are text content, not HTTP bodies.
        if (IsClosed)
            throw new InvalidOperationException($"the MCP call {callId} has already closed");
        if (Interlocked.Exchange(ref _answered, 1) != 0)
            throw new InvalidOperationException($"the MCP call {callId} has already been answered");

        try
        {
            await WriteAsync(McpJson.Text(callId, text ?? message.ToText(), status >= 400), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Answers a call that timed out or was abandoned, unless it has already been answered.</summary>
    public async Task ExpireAsync(string error)
    {
        if (Interlocked.Exchange(ref _answered, 1) != 0)
        {
            await CloseAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await WriteAsync(McpJson.Error(callId, -32000, error), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client went away; there is nobody left to tell.
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>If nothing answered, tells the client the pipeline didn't, before closing.</summary>
    protected override async ValueTask OnFinishedAsync()
    {
        if (Interlocked.Exchange(ref _answered, 1) == 0)
        {
            try
            {
                await WriteAsync(McpJson.Error(callId, -32000, "the pipeline didn't answer."), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The client went away.
            }
        }
        await CloseAsync().ConfigureAwait(false);
    }

    /// <summary>Releases the response when the lease closes, whether it was answered or abandoned.</summary>
    protected override ValueTask OnClosedAsync()
    {
        try
        {
            http.Response.Close();
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // Already closed by the client or the listener.
        }
        return ValueTask.CompletedTask;
    }

    private async Task WriteAsync(byte[] body, CancellationToken cancellationToken)
    {
        var response = http.Response;
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        context.CountBytes(0, body.Length);
    }
}
