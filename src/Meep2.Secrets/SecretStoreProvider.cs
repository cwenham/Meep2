using System.Collections.Concurrent;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;

namespace Meep2.Secrets;

/// <summary>
/// The host's vault, opened once and shared by every pipeline it runs. Each module gets a
/// <see cref="PipelineSecretStore"/> bound to who is asking; disposing the provider locks the vault.
/// </summary>
/// <remarks>
/// In an interactive <c>meep run</c>, <see cref="Ask"/> lets the person allow a read the allow-list refuses (Q675).
/// What they allow for the run is kept here, so it ends with the run; what they allow always is written to the vault.
/// </remarks>
public sealed class SecretStoreProvider(SecretStoreOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly SemaphoreSlim _asking = new(1, 1);
    private readonly ConcurrentDictionary<string, SecretAnswer> _answers = new(StringComparer.Ordinal);
    private SecretStore? _store;
    private bool _disposed;

    // Why the vault couldn't be opened for modules' own keys, when it was tried before a pipeline started, so a passphrase
    // that wasn't given isn't asked for again in the middle of its output.
    private SecretStoreException? _unopened;

    /// <summary>
    /// Asks the person running the pipeline whether a module may read a secret its allow-list doesn't name: on a
    /// terminal, in <c>meep run</c>. Null where nobody can be asked, as in the daemon, and the read is refused saying how
    /// to allow it. Only one question is asked at a time, and each secret and asker only once a run.
    /// </summary>
    public Func<SecretQuestion, CancellationToken, ValueTask<SecretAnswer>>? Ask { get; init; }

    /// <summary>The store a module reads through, bound to who is asking.</summary>
    public ISecretStore For(SecretAsker asker)
    {
        ArgumentNullException.ThrowIfNull(asker);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new PipelineSecretStore(this, asker);
    }

    /// <summary>
    /// Opens the vault now rather than at the first read, as a host does before a pipeline that reads secrets starts
    /// (Q676), so a passphrase is asked for before the pipeline's output begins, and a pipeline that couldn't read its
    /// secrets isn't started. A wrong passphrase is asked for again, up to <paramref name="attempts"/> times in all.
    /// With no vault there's nothing to open, and nothing is asked.
    /// </summary>
    /// <exception cref="SecretStoreException">There's a vault, and it couldn't be opened.</exception>
    public async ValueTask OpenNowAsync(int attempts = 3, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        if (_store is not null || !File.Exists(options.File))
            return;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await StoreAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SecretWrongPassphraseException) when (attempt < attempts)
            {
            }
        }
    }

    /// <summary>
    /// Opens the vault as <see cref="OpenNowAsync"/> does, before a pipeline starts whose modules only want keys of their
    /// own (<see cref="UsesOwnKeyAttribute"/>). One that can't be opened stops nothing: each module that asks is told why.
    /// </summary>
    public async ValueTask OpenForOwnKeysAsync(int attempts = 3, CancellationToken cancellationToken = default)
    {
        _unopened = null;
        try
        {
            await OpenNowAsync(attempts, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreException exception)
        {
            _unopened = exception;
        }
    }

    /// <summary>
    /// The key <paramref name="asker"/>'s plugin has for a purpose of its own, or <see cref="OwnKey.None"/> if there's no
    /// vault. No allow-list is asked: nobody put the key there, and another plugin gets another one.
    /// </summary>
    internal async ValueTask<OwnKey> OwnKeyAsync(string purpose, SecretAsker asker, CancellationToken cancellationToken)
    {
        if (_store is null && !File.Exists(options.File))
            return OwnKey.None;
        if (_store is null && _unopened is { } why)
            throw new SecretStoreException(why.Message, why);
        var store = await StoreAsync(cancellationToken).ConfigureAwait(false);
        return await store.OwnKeyAsync(asker.Plugin ?? "", purpose, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Zeroes the master key if the vault was opened.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_store is not null)
            await _store.DisposeAsync().ConfigureAwait(false);
        _opening.Dispose();
        _asking.Dispose();
    }

    /// <summary>
    /// Reads a secret for <paramref name="asker"/>: what the allow-list allows, or what the person allows when asked.
    /// </summary>
    internal async ValueTask<SecretLease> GetAsync(SecretName name, SecretAsker asker, CancellationToken cancellationToken)
    {
        var store = await StoreAsync(cancellationToken).ConfigureAwait(false);
        var use = SecretUse.Of(asker);
        var entry = use.Entry();
        var key = entry is null ? null : name.Value + "\u0000" + entry;
        if (key is not null && _answers.TryGetValue(key, out var earlier) && earlier == SecretAnswer.ThisRun)
            return await store.GetAllowedForThisRunAsync(name, cancellationToken).ConfigureAwait(false);
        try
        {
            return await store.GetAsync(name, use, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretAccessDeniedException) when (Ask is not null && key is not null && !_answers.ContainsKey(key))
        {
            switch (await AskAsync(new SecretQuestion(name, asker, entry!), key, cancellationToken).ConfigureAwait(false))
            {
                case SecretAnswer.ThisRun:
                    return await store.GetAllowedForThisRunAsync(name, cancellationToken).ConfigureAwait(false);
                case SecretAnswer.Always:
                    return await store.GetAsync(name, use, cancellationToken).ConfigureAwait(false);
                default:
                    throw;
            }
        }
    }

    /// <summary>The open vault, opening it on first use.</summary>
    internal async ValueTask<SecretStore> StoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_store is not null)
            return _store;
        await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_store is null)
                _store = await SecretStore.OpenAsync(options, cancellationToken).ConfigureAwait(false);
            return _store;
        }
        finally
        {
            _opening.Release();
        }
    }

    // One question at a time. A second module asking the same while the first waited gets the first's answer.
    private async ValueTask<SecretAnswer> AskAsync(SecretQuestion question, string key, CancellationToken cancellationToken)
    {
        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_answers.TryGetValue(key, out var answered))
                return answered;
            var answer = await Ask!(question, cancellationToken).ConfigureAwait(false);
            if (answer == SecretAnswer.Always)
            {
                var store = await StoreAsync(cancellationToken).ConfigureAwait(false);
                await store.AllowAsync(question.Secret, question.Entry, cancellationToken).ConfigureAwait(false);
            }
            _answers[key] = answer;
            return answer;
        }
        finally
        {
            _asking.Release();
        }
    }
}
