namespace Meep2.Secrets;

/// <summary>Something went wrong with the vault: it's missing, locked, damaged, or the passphrase doesn't open it.</summary>
public class SecretStoreException : Exception
{
    /// <summary>Creates the exception.</summary>
    public SecretStoreException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with the exception behind it.</summary>
    public SecretStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>There's no secret with the name asked for.</summary>
public sealed class SecretNotFoundException : SecretStoreException
{
    /// <summary>Creates the exception.</summary>
    public SecretNotFoundException(string message)
        : base(message)
    {
    }
}

/// <summary>The pipeline or plugin asking may not use this secret.</summary>
public sealed class SecretAccessDeniedException : SecretStoreException
{
    /// <summary>Creates the exception.</summary>
    public SecretAccessDeniedException(string message)
        : base(message)
    {
    }
}

/// <summary>The vault is open but locked: its master key has been zeroed.</summary>
public sealed class SecretLockedException : SecretStoreException
{
    /// <summary>Creates the exception.</summary>
    public SecretLockedException(string message)
        : base(message)
    {
    }
}

/// <summary>The passphrase given doesn't open the vault, so asking again may help.</summary>
public sealed class SecretWrongPassphraseException : SecretStoreException
{
    /// <summary>Creates the exception.</summary>
    public SecretWrongPassphraseException(string message, Exception? innerException = null)
        : base(message, innerException!)
    {
    }
}
