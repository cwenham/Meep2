namespace Meep2.Tests.Support;

/// <summary>Keeps the library's fetched books off the network in tests: they use only copies already kept.</summary>
public static class Offline
{
    [Before(HookType.TestSession)]
    public static void KeepTheLibraryOffline() => Environment.SetEnvironmentVariable("MEEP_LIBRARY_OFFLINE", "1");
}
