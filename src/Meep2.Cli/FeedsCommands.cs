using Meep2.Plugins;

namespace Meep2.Cli;

/// <summary>meep feeds: the NuGet feeds <c>#plugin nuget:</c> lines install from (Q620 to Q622).</summary>
internal static class FeedsCommands
{
    public const string Usage = "Change the NuGet feeds plugins come from with: meep feeds add <https:// address or folder>, meep feeds remove <feed>, or meep feeds list.";

    // meep feeds add <feed>: puts a feed before nuget.org.
    public static async Task<int> AddAsync(string feed, PluginOptions options, TextWriter output, TextWriter error)
    {
        if (await LoadAsync(options, error).ConfigureAwait(false) is not { } feeds)
            return 1;
        string normal;
        try
        {
            normal = NuGetFeeds.Normalise(feed, Directory.GetCurrentDirectory());
        }
        catch (FormatException exception)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
        if (!normal.Contains("://", StringComparison.Ordinal) && !Directory.Exists(normal))
        {
            await error.WriteLineAsync($"There's no folder {normal}. Make it, or give a feed's https:// address.").ConfigureAwait(false);
            return 1;
        }
        if (!feeds.Add(normal))
        {
            await output.WriteLineAsync($"{normal} is a feed already.").ConfigureAwait(false);
            return 0;
        }
        if (await SaveAsync(feeds, error).ConfigureAwait(false) is { } failed)
            return failed;
        await OverriddenAsync(options, error).ConfigureAwait(false);
        var before = feeds.Feeds.SkipWhile(f => f != normal).Skip(1).FirstOrDefault();
        await output.WriteLineAsync(before is null
            ? $"Added {normal}. NuGet plugins come from it now."
            : $"Added {normal}, searched before {Name(before)}, so a package it has is never taken from there instead.").ConfigureAwait(false);
        return 0;
    }

    // meep feeds remove <feed>: takes a feed out, as written or as add would write it.
    public static async Task<int> RemoveAsync(string feed, PluginOptions options, TextWriter output, TextWriter error)
    {
        if (await LoadAsync(options, error, forRemove: true).ConfigureAwait(false) is not { } feeds)
            return 1;
        var removed = feeds.Remove(feed.Trim());
        if (!removed)
        {
            try
            {
                removed = feeds.Remove(NuGetFeeds.Normalise(feed, Directory.GetCurrentDirectory()));
            }
            catch (FormatException)
            {
                // Not one add would have written, so not in the list either.
            }
        }
        if (!removed)
        {
            await error.WriteLineAsync($"{feed} isn't one of the feeds. meep feeds list shows them.").ConfigureAwait(false);
            return 1;
        }
        if (await SaveAsync(feeds, error).ConfigureAwait(false) is { } failed)
            return failed;
        await OverriddenAsync(options, error).ConfigureAwait(false);
        await output.WriteLineAsync(feeds.Feeds.Count == 0
            ? $"Removed {feed}. There are no feeds left, so NuGet plugins can't be installed until you add one."
            : $"Removed {feed}.").ConfigureAwait(false);
        return 0;
    }

    // meep feeds list: the feeds, in the order they're searched.
    public static async Task<int> ListAsync(PluginOptions options, TextWriter output, TextWriter error)
    {
        if (!string.IsNullOrWhiteSpace(options.NuGetFeedsVariable))
        {
            IReadOnlyList<string> fromVariable;
            try
            {
                fromVariable = NuGetFeeds.FromVariable(options.NuGetFeedsVariable, Directory.GetCurrentDirectory());
            }
            catch (PluginException exception)
            {
                await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
                return 1;
            }
            var at = 0;
            foreach (var feed in fromVariable)
                await output.WriteLineAsync($"{++at}. {feed}").ConfigureAwait(false);
            await output.WriteLineAsync($"These come from {NuGetFeeds.Variable}, which is used in place of {options.NuGetFeedsFile}.").ConfigureAwait(false);
            return 0;
        }
        if (await LoadAsync(options, error).ConfigureAwait(false) is not { } feeds)
            return 1;
        if (feeds.Feeds.Count == 0)
        {
            await output.WriteLineAsync($"There are no feeds, so NuGet plugins can't be installed. Add one with meep feeds add. They're kept in {feeds.Path}.").ConfigureAwait(false);
            return 0;
        }
        var number = 0;
        foreach (var feed in feeds.Feeds)
            await output.WriteLineAsync($"{++number}. {feed}").ConfigureAwait(false);
        if (!File.Exists(feeds.Path))
            await output.WriteLineAsync($"That's the default. meep feeds add keeps your own in {feeds.Path}.").ConfigureAwait(false);
        return 0;
    }

    // A change to the file does nothing while the environment variable is set, so say so.
    private static async Task OverriddenAsync(PluginOptions options, TextWriter error)
    {
        if (!string.IsNullOrWhiteSpace(options.NuGetFeedsVariable))
            await error.WriteLineAsync($"{NuGetFeeds.Variable} is set, so Meep uses its feeds in place of this list until it's unset.").ConfigureAwait(false);
    }

    private static string Name(string feed) => feed == NuGetFeeds.NuGetOrg ? "nuget.org" : feed;

    // The list, or null having said why it can't be read. Removing still works on a list with a bad line, so the
    // line can be taken out.
    private static async Task<NuGetFeeds?> LoadAsync(PluginOptions options, TextWriter error, bool forRemove = false)
    {
        try
        {
            return NuGetFeeds.Load(options.NuGetFeedsFile, lenient: forRemove);
        }
        catch (Exception exception) when (exception is PluginException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task<int?> SaveAsync(NuGetFeeds feeds, TextWriter error)
    {
        try
        {
            await feeds.SaveAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"Couldn't write {feeds.Path}: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
    }
}
