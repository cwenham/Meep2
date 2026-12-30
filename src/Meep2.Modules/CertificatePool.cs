using System.Security.Cryptography.X509Certificates;

namespace Meep2.Modules;

/// <summary>
/// Certificates with their keys, loaded for servers and shared by everything that rents the same ones (Q681). On macOS
/// every certificate with a key goes through a temporary keychain, which takes about a second, one at a time for the
/// whole machine, so a dozen Listens each loading their own wait a dozen seconds.
/// </summary>
/// <remarks>
/// Certificates are pooled by their files' contents, so a file changed since it was loaded is loaded afresh. One nothing
/// has rented is kept for <see cref="IdleTime"/> before it's disposed, so a pipeline reloaded, a source restarted or a
/// Listen moved to a new port doesn't load it again. A pinned certificate, such as meep://'s own, is kept for the life
/// of the process. Renters get the shared certificate itself, so they give it back by disposing their lease, and never
/// dispose the certificate.
/// </remarks>
internal sealed class CertificatePool(TimeProvider time, TimeSpan idleTime)
{
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Lock _changing = new();

    /// <summary>The pool Listens rent from, which keeps an idle certificate for a minute.</summary>
    public static CertificatePool Shared { get; } = new(TimeProvider.System, TimeSpan.FromSeconds(60));

    /// <summary>How long a certificate nothing has rented is kept before it's disposed.</summary>
    public TimeSpan IdleTime => idleTime;

    /// <summary>
    /// Rents the certificate in these files, once the pipeline's own credential is found to hold
    /// <c>meep.files.read</c> for each (Q317). It loads on the thread pool, so a Listen stopped while it waits for the
    /// keychain stops at once; a certificate that arrives after that goes back to the pool (Q683).
    /// </summary>
    public async Task<CertificateLease> RentAsync(string certificate, string? key, SDK.Modules.ModuleContext context, CancellationToken cancellationToken)
    {
        context.DemandFile(SDK.Security.MeepPermissions.FilesRead, null, certificate, carryMark: false);
        if (key is not null)
            context.DemandFile(SDK.Security.MeepPermissions.FilesRead, null, key, carryMark: false);
        var loading = Task.Run(() => Rent(certificate, key), CancellationToken.None);
        try
        {
            return await loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = loading.ContinueWith(static rented => rented.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>Rents the certificate in these files, loading them unless the pool holds the same contents.</summary>
    public CertificateLease Rent(string certificate, string? key)
    {
        var files = CertificateFiles.Read(certificate, key);
        return Rent(files.Id, files.Load, pinned: false);
    }

    /// <summary>
    /// Rents a certificate made by <paramref name="make"/> the first time <paramref name="name"/> is asked for, and kept
    /// for the life of the process.
    /// </summary>
    public CertificateLease RentPinned(string name, Func<X509Certificate2> make) => Rent("pinned:" + name, () => new ServerCertificate(make(), []), pinned: true);

    private CertificateLease Rent(string id, Func<ServerCertificate> load, bool pinned)
    {
        Entry entry;
        lock (_changing)
        {
            if (!_entries.TryGetValue(id, out entry!))
                _entries[id] = entry = new Entry(id, load, pinned);
            entry.Renters++;
            entry.Idle?.Dispose();
            entry.Idle = null;
        }
        try
        {
            return new CertificateLease(entry.Certificate.Value, () => Return(entry));
        }
        catch
        {
            Return(entry, failed: true);
            throw;
        }
    }

    // The last renter to give it back starts its idle time. One that failed to load isn't kept.
    private void Return(Entry entry, bool failed = false)
    {
        lock (_changing)
        {
            if (--entry.Renters > 0 || entry.Pinned)
                return;
            if (!failed && idleTime > TimeSpan.Zero)
            {
                entry.Idle = time.CreateTimer(_ => Expire(entry), null, idleTime, Timeout.InfiniteTimeSpan);
                return;
            }
            Remove(entry);
        }
        Dispose(entry);
    }

    // Idle for its whole time: disposed, unless it was rented again meanwhile.
    private void Expire(Entry entry)
    {
        lock (_changing)
        {
            if (entry.Renters > 0 || entry.Idle is null)
                return;
            entry.Idle.Dispose();
            entry.Idle = null;
            Remove(entry);
        }
        Dispose(entry);
    }

    private void Remove(Entry entry)
    {
        if (_entries.TryGetValue(entry.Id, out var current) && current == entry)
            _entries.Remove(entry.Id);
    }

    private static void Dispose(Entry entry)
    {
        if (entry.Certificate.IsValueCreated)
            entry.Certificate.Value.Dispose();
    }

    // A certificate loaded once, however many rent it at the same moment.
    private sealed class Entry(string id, Func<ServerCertificate> load, bool pinned)
    {
        public string Id { get; } = id;

        public bool Pinned { get; } = pinned;

        public Lazy<ServerCertificate> Certificate { get; } = new(load, LazyThreadSafetyMode.ExecutionAndPublication);

        public int Renters { get; set; }

        public ITimer? Idle { get; set; }
    }
}

/// <summary>
/// A certificate rented from a <see cref="CertificatePool"/>, as a server presents it (Q681). Disposing the lease gives
/// the certificate back; it and those between it and its root are the pool's to dispose.
/// </summary>
internal sealed class CertificateLease : IDisposable
{
    private Action? _return;

    public CertificateLease(ServerCertificate certificate, Action giveBack)
    {
        Certificate = certificate.Certificate;
        Between = certificate.Between;
        _return = giveBack;
    }

    /// <summary>The certificate. Not to be disposed: others may be presenting it.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>The certificates between it and its root, to send with it (Q861). Not to be disposed either.</summary>
    public IReadOnlyList<X509Certificate2> Between { get; }

    /// <summary>Gives the certificate back to the pool, once however often it's called.</summary>
    public void Dispose() => Interlocked.Exchange(ref _return, null)?.Invoke();
}
