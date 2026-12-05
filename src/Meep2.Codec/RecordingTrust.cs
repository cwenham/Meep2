using Meep2.Security;

namespace Meep2.Codec;

/// <summary>
/// Which runs of a recording this machine vouches for when replaying them (Q436): those signed with a key it trusts to
/// sign recordings. Their signatures are checked as they're read (<see cref="RecordingReader"/>); this says whether the
/// signer is one to believe about what can't be checked again, such as which challenges were issued.
/// </summary>
/// <param name="authorityOf">The name of the authority trusted to sign recordings with a key, in OpenSSH's form, or null if none is.</param>
public sealed class RecordingTrust(Func<string, string?> authorityOf)
{
    private readonly Dictionary<string, string?> _authorities = new(StringComparer.Ordinal);

    /// <summary>Trusts no signer: every recording replays as untrusted input.</summary>
    public static RecordingTrust None { get; } = new(_ => null);

    /// <summary>Trusts the authorities <paramref name="store"/> trusts to sign recordings, or none if there's no store.</summary>
    public static RecordingTrust Of(TrustStore? store) => store is null ? None : new(key =>
    {
        try
        {
            return store.RecordingAuthority(PublicKey.Parse("the recording's signer", key))?.Name;
        }
        catch (FormatException)
        {
            return null;
        }
    });

    /// <summary>The authority that signed the run <paramref name="header"/> begins, if it's one trusted here, or null.</summary>
    public string? AuthorityOf(RecordingHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.SigningKey is not { } key)
            return null;
        lock (_authorities)
        {
            if (!_authorities.TryGetValue(key, out var authority))
                _authorities[key] = authority = authorityOf(key);
            return authority;
        }
    }

    /// <summary>Whether the run <paramref name="header"/> begins is vouched for: signed by an authority trusted here.</summary>
    public bool Vouches(RecordingHeader header) => AuthorityOf(header) is not null;

    /// <summary><paramref name="options"/>, vouched for if <paramref name="segment"/>'s run is.</summary>
    public BuildOptions For(RecordedSegment segment, BuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(options);
        var vouched = Vouches(segment.Header);
        return options.Vouched == vouched ? options : options with { Vouched = vouched };
    }
}
