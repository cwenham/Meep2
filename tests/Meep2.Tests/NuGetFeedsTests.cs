using Meep2.Cli;
using Meep2.Plugins;
using Meep2.Tests.Support;

namespace Meep2.Tests;

/// <summary>The NuGet feeds plugins install from, and meep feeds (nuget-feeds.md, Q620 to Q622).</summary>
public class NuGetFeedsTests
{
    private const string ShoutTwice = """
        #plugin nuget:Meep2.TestPlugin 1.0.0
        Interval 10ms count=2
            Shout "tick {msg.Count}"
                Where msg is Shouted
                    WriteLine "{msg.Text}"
        """;

    [Test]
    public async Task Without_a_list_plugins_come_from_nuget_org_alone()
    {
        using var folder = new TemporaryFolder();
        var options = new PluginOptions { Home = folder.Path };

        await Assert.That(options.NuGetFeeds()).IsEquivalentTo([NuGetFeeds.NuGetOrg]);
    }

    [Test]
    [Arguments("https://pkgs.example.com/v3/index.json")]
    [Arguments("http://localhost:5555/v3/index.json")]
    [Arguments("http://127.0.0.1/v3/index.json")]
    [Arguments("http://[::1]:5555/v3/index.json")]
    public async Task Https_feeds_and_plain_http_on_this_machine_are_allowed(string feed)
    {
        await Assert.That(NuGetFeeds.WhyNot(feed)).IsNull();
    }

    [Test]
    [Arguments("http://pkgs.example.com/v3/index.json", "plain http://")]
    [Arguments("https://me:secret@pkgs.example.com/v3/index.json", "has a name or password in it")]
    [Arguments("ftp://pkgs.example.com/feed", "isn't an https:// address or a folder")]
    [Arguments("packages", "isn't a full path")]
    public async Task Other_feeds_are_refused_saying_why(string feed, string reason)
    {
        await Assert.That(NuGetFeeds.WhyNot(feed)).Contains(reason);
    }

    [Test]
    public async Task A_feed_is_written_as_nuget_orgs_address_or_a_folders_full_path()
    {
        using var folder = new TemporaryFolder();

        await Assert.That(NuGetFeeds.Normalise("nuget.org", folder.Path)).IsEqualTo(NuGetFeeds.NuGetOrg);
        await Assert.That(NuGetFeeds.Normalise("packages/", folder.Path)).IsEqualTo(Path.Combine(folder.Path, "packages"));
        await Assert.That(() => NuGetFeeds.Normalise("http://pkgs.example.com/v3/index.json", folder.Path)).Throws<FormatException>();
    }

    [Test]
    public async Task A_feed_added_goes_before_nuget_org_and_one_listed_already_isnt_added_again()
    {
        using var folder = new TemporaryFolder();
        var feeds = NuGetFeeds.Load(Path.Combine(folder.Path, "nuget-feeds"));

        var first = feeds.Add("/srv/first");
        var second = feeds.Add("/srv/second");
        var again = feeds.Add("/srv/first");

        await Assert.That(first && second && !again).IsTrue();
        await Assert.That(feeds.Feeds).IsEquivalentTo(["/srv/first", "/srv/second", NuGetFeeds.NuGetOrg]);
    }

    [Test]
    public async Task The_cli_adds_a_folder_and_a_nuget_plugin_installs_from_it()
    {
        using var lab = new PluginLab();
        var feed = lab.SignedFeed();
        var file = Path.Combine(lab.Path, "shout.meep");
        await File.WriteAllTextAsync(file, ShoutTwice);

        var added = await Cli(lab.Options, "feeds", "add", feed);
        var listed = await Cli(lab.Options, "feeds", "list");
        var ran = await Cli(lab.Options, "run", file);

        await Assert.That(added.Code).IsEqualTo(0);
        await Assert.That(added.Output).Contains($"Added {feed}, searched before nuget.org");
        await Assert.That(listed.Output.ReplaceLineEndings("\n")).IsEqualTo($"1. {feed}\n2. {NuGetFeeds.NuGetOrg}\n");
        await Assert.That(ran.Error).IsEmpty();
        await Assert.That(ran.Output.ReplaceLineEndings("\n")).IsEqualTo("TICK 1!\nTICK 2!\n");
        await Assert.That(File.Exists(Path.Combine(lab.Options.Cache, "nuget", "meep2.testplugin", "1.0.0", "Meep2.TestPlugin.Words.dll"))).IsTrue();
    }

    [Test]
    public async Task The_list_is_read_each_time_a_plugin_is_installed()
    {
        using var lab = new PluginLab();
        var feed = lab.SignedFeed();
        var installer = new PluginInstaller(lab.Options);
        Directory.CreateDirectory(lab.Options.Home);
        await File.WriteAllTextAsync(lab.Options.NuGetFeedsFile, "# none yet\n");
        var directive = new Meep2.Meeplang.Syntax.PluginDirective(Meep2.Meeplang.Syntax.PluginOrigin.NuGet, "Meep2.TestPlugin", "1.0.0", null, default);

        var before = await Assert.That(async () => { await installer.InstallAsync(directive); }).Throws<PluginException>();
        await File.AppendAllTextAsync(lab.Options.NuGetFeedsFile, feed + "\n");
        var installed = await installer.InstallAsync(directive);

        await Assert.That(before!.Message).Contains("There are no NuGet feeds to install from");
        await Assert.That(installed.Packages.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_line_that_isnt_a_feed_stops_nuget_plugins_saying_which_and_can_be_removed()
    {
        using var lab = new PluginLab();
        Directory.CreateDirectory(lab.Options.Home);
        await File.WriteAllTextAsync(lab.Options.NuGetFeedsFile, "# feeds\nhttp://pkgs.example.com/v3/index.json\n");
        var file = Path.Combine(lab.Path, "shout.meep");
        await File.WriteAllTextAsync(file, ShoutTwice);

        var ran = await Cli(lab.Options, "run", file);
        var removed = await Cli(lab.Options, "feeds", "remove", "http://pkgs.example.com/v3/index.json");
        var listed = await Cli(lab.Options, "feeds", "list");

        await Assert.That(ran.Code).IsNotEqualTo(0);
        await Assert.That(ran.Error).Contains($"Line 2 of {lab.Options.NuGetFeedsFile} isn't a feed Meep can use: http://pkgs.example.com/v3/index.json is plain http://");
        await Assert.That(removed.Code).IsEqualTo(0);
        await Assert.That(listed.Output).Contains("There are no feeds");
    }

    [Test]
    public async Task The_cli_refuses_a_folder_that_isnt_there_and_plain_http()
    {
        using var lab = new PluginLab();

        var missing = await Cli(lab.Options, "feeds", "add", Path.Combine(lab.Path, "nowhere"));
        var http = await Cli(lab.Options, "feeds", "add", "http://pkgs.example.com/v3/index.json");

        await Assert.That(missing.Error).Contains("There's no folder");
        await Assert.That(http.Code).IsEqualTo(2);
        await Assert.That(http.Error).Contains("Use https://.");
        await Assert.That(File.Exists(lab.Options.NuGetFeedsFile)).IsFalse();
    }

    [Test]
    public async Task The_environment_variable_is_used_in_place_of_the_file()
    {
        using var lab = new PluginLab();
        var feed = lab.SignedFeed();
        var options = lab.Options with { NuGetFeedsVariable = $" nuget.org ; {feed};{feed}" };
        Directory.CreateDirectory(options.Home);
        await File.WriteAllTextAsync(options.NuGetFeedsFile, "/srv/from-the-file\n");

        var listed = await Cli(options, "feeds", "list");
        var added = await Cli(options, "feeds", "add", lab.Path);

        await Assert.That(options.NuGetFeeds()).IsEquivalentTo([NuGetFeeds.NuGetOrg, feed]);
        await Assert.That(listed.Output.ReplaceLineEndings("\n")).StartsWith($"1. {NuGetFeeds.NuGetOrg}\n2. {feed}\nThese come from MEEP_NUGET_FEEDS");
        await Assert.That(added.Error).Contains("MEEP_NUGET_FEEDS is set, so Meep uses its feeds in place of this list");
    }

    [Test]
    public async Task A_feed_in_the_environment_variable_that_isnt_one_is_refused_saying_so()
    {
        using var folder = new TemporaryFolder();
        var options = new PluginOptions { Home = folder.Path, NuGetFeedsVariable = "http://pkgs.example.com/v3/index.json" };

        var refused = await Assert.That(() => options.NuGetFeeds()).Throws<PluginException>();

        await Assert.That(refused!.Message).Contains("MEEP_NUGET_FEEDS has http://pkgs.example.com/v3/index.json, which isn't a feed Meep can use");
    }

    private static async Task<(int Code, string Output, string Error)> Cli(PluginOptions options, params string[] args)
    {
        var output = new SharedText();
        var error = new SharedText();
        var code = await Wait.For(MeepCommand.RunAsync(args, output, error, options, CancellationToken.None));
        return (code, output.ToString(), error.ToString());
    }
}
