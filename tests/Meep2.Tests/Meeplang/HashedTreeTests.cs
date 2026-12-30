using System.Text;
using System.Text.Json;
using Meep2.Daemon;
using Meep2.Modules;
using Meep2.Secrets;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Secrets;
using Meep2.SDK.Security;
using Meep2.SDK.State;
using Meep2.Shared;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>
/// Trees whose words are hashed with a key from the vault, so their files alone don't show them (sensitivity.md, Q935):
/// the hash, the key, and what Learn, Classify and Forget do with and without it.
/// </summary>
public sealed class HashedTreeTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private string NewFile() => Path.Combine(_folder.Path, $"tree-{Guid.NewGuid():N}.json");

    // A Meep folder of its own, with a vault in it unless told not to make one.
    private async Task<SecretStoreOptions> HomeAsync(string name, bool vault = true)
    {
        var options = new SecretStoreOptions
        {
            Home = Path.Combine(_folder.Path, name),
            Wrapper = SecretWrapper.Passphrase,
            Passphrase = _ => ValueTask.FromResult("right"),
            Iterations = 1_000,
        };
        if (vault)
            await (await SecretStore.CreateAsync(options)).DisposeAsync();
        return options;
    }

    private static WordHash Hash(byte key) => WordHash.With(new OwnKey(Enumerable.Repeat(key, OwnKey.Size).ToArray()));

    private static string LearnText(string file, string text = "gravity experiment in the laboratory", string then = "") => $$"""
        Interval 1ms count=1 payload="{{text}}"
            Learn "topics" class="Science" text=msg.Payload file="{{file}}"
                Classify "topics" text=msg.Payload file="{{file}}" min-training=1
                    Sink
        {{then}}
        """;

    // Runs a pipeline with the vault in this home, opened before it starts as a host does.
    private static async Task<TestRun> RunAsync(string text, SecretStoreOptions home)
    {
        await using var vault = new SecretStoreProvider(home);
        await vault.OpenForOwnKeysAsync(attempts: 1);
        return await TestRun.Start(text, secrets: vault.For);
    }

    private static string? ClassIn(TestRun run) => run.At("Sink").OfType<ClassifiedMessage>().Single().Class;

    // Learn's error, which Classify passes on.
    private static string ProblemIn(TestRun run) => run.At("Sink").OfType<ErrorMessage>().Single().Error;

    [Test]
    [Arguments(0, "310E0EDD47DB6F72")]
    [Arguments(1, "FD67DC93C539F874")]
    [Arguments(2, "5A4FA9D909806C0D")]
    [Arguments(7, "37D1018BF50002AB")]
    [Arguments(8, "6224939A79F5F593")]
    [Arguments(15, "E545BE4961CA29A1")]
    [Arguments(63, "724506EB4C328A95")]
    public async Task SipHash_gives_what_its_authors_published(int length, string expected)
    {
        // Their key is 0 to 15, and each text is 0, 1, 2 and so on. OpenSSL's gives the same.
        var hash = SipHash.Of([.. Enumerable.Range(0, SipHash.KeySize).Select(i => (byte)i)], [.. Enumerable.Range(0, length).Select(i => (byte)i)]);
        await Assert.That(Convert.ToHexString(BitConverter.GetBytes(hash))).IsEqualTo(expected);
    }

    [Test]
    public async Task A_hashed_tree_answers_as_one_that_keeps_words_does()
    {
        string[][] taught =
        [
            ["Science", "The experiment measured the quantum state of electrons in the laboratory."],
            ["Science", "Astronomers observed a distant galaxy with the new telescope."],
            ["Business", "The company reported quarterly profits and its shares rose on the market."],
            ["History", "Medieval castles were built to defend the kingdom from invaders."],
        ];
        var (words, hashed) = (BayesTree.Open(NewFile()), BayesTree.Open(NewFile()));
        await Assert.That(hashed.KeepWords(Hash(1))).IsEqualTo(WordsKept.AsOffered); // it has no words yet
        foreach (var lesson in taught)
        {
            words.Learn(lesson[0], lesson[1]);
            hashed.Learn(lesson[0], lesson[1]);
        }

        foreach (var text in new[] { "a telescope in the laboratory", "shares in castles", "nothing it knows", "The the THE" })
            await Assert.That(hashed.Scores(text)).IsEquivalentTo(words.Scores(text));
        await Assert.That(hashed.Forget("Business")).IsTrue();
        words.Forget("Business");
        await Assert.That(hashed.Scores("shares in castles")).IsEquivalentTo(words.Scores("shares in castles"));
    }

    [Test]
    public async Task Learn_keeps_no_words_in_a_trees_file_where_theres_a_vault_and_a_later_run_reads_it()
    {
        var (home, file) = (await HomeAsync("home"), NewFile());

        var run = await RunAsync(LearnText(file), home);
        await Assert.That(ClassIn(run)).IsEqualTo("Science");
        await Assert.That(run.Unhandled).IsEmpty();
        await Assert.That(run.Notices).IsEmpty(); // a new tree needs nothing said

        var saved = await File.ReadAllTextAsync(file);
        foreach (var word in BayesTree.Words("gravity experiment in the laboratory"))
            await Assert.That(saved).DoesNotContain(word);
        using (var json = JsonDocument.Parse(saved))
        {
            await Assert.That(json.RootElement.GetProperty("hashedWith").GetString()!.Length).IsEqualTo(11);
            var science = json.RootElement.GetProperty("classes").GetProperty("Science"); // the class's name can still be read
            await Assert.That(science.GetProperty("words").EnumerateObject().Count()).IsEqualTo(5);
        }

        // Another run, with the vault opened again, has the same key, and so it does after the vault's own key is changed.
        await Assert.That(ClassIn(await RunAsync(LearnText(file), home))).IsEqualTo("Science");
        await using (var store = await SecretStore.OpenAsync(home))
            await store.RotateAsync();
        var last = await RunAsync(LearnText(file), home);
        await Assert.That(ClassIn(last)).IsEqualTo("Science");
        await Assert.That(last.Unhandled).IsEmpty();
        await Assert.That(BayesTree.Open(file).Classes["Science"]).IsEqualTo(3);
    }

    [Test]
    public async Task A_tree_saved_in_words_is_hashed_when_its_next_saved_and_says_so_once()
    {
        var file = NewFile();
        var bare = await TestRun.Start(LearnText(file)); // no vault
        await Assert.That(bare.Notices).IsEmpty();
        await Assert.That(await File.ReadAllTextAsync(file)).Contains("gravity");

        var home = await HomeAsync("home");
        var run = await RunAsync(LearnText(file), home);
        await Assert.That(ClassIn(run)).IsEqualTo("Science");
        await Assert.That(run.Notices.Single()).Contains("keeps its words hashed from now on").And.Contains("An older copy of it still does.");

        var saved = await File.ReadAllTextAsync(file);
        await Assert.That(saved).DoesNotContain("gravity");
        using var json = JsonDocument.Parse(saved);
        var science = json.RootElement.GetProperty("classes").GetProperty("Science");
        await Assert.That(science.GetProperty("documents").GetInt64()).IsEqualTo(2);
        await Assert.That(science.GetProperty("words").EnumerateObject().All(w => w.Value.GetInt64() == 2)).IsTrue(); // what it knew went on counting
        await Assert.That((await RunAsync(LearnText(file), home)).Notices).IsEmpty();
    }

    [Test]
    public async Task A_tree_whose_key_isnt_here_says_why_and_is_left_alone_until_its_forgotten()
    {
        var (home, file) = (await HomeAsync("home"), NewFile());
        await RunAsync(LearnText(file), home);
        var saved = await File.ReadAllTextAsync(file);

        var none = await RunAsync(LearnText(file), await HomeAsync("none", vault: false));
        await Assert.That(ProblemIn(none)).Contains("its words are hashed").And.Contains("There's no vault here now.");

        var other = await RunAsync(LearnText(file), await HomeAsync("other"));
        await Assert.That(ProblemIn(other)).Contains("This machine's vault has another key");

        var locked = await RunAsync(LearnText(file), home with { Passphrase = _ => ValueTask.FromResult("wrong") });
        await Assert.That(ProblemIn(locked)).Contains("The vault couldn't be opened:");

        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo(saved);

        // Forgetting needs no key, and then the tree is this vault's.
        var afresh = await RunAsync($"Interval 1ms count=1\n    Forget \"topics\" file=\"{file}\"", await HomeAsync("third"));
        await Assert.That(afresh.Unhandled).IsEmpty();
        await Assert.That(File.Exists(file)).IsFalse();
    }

    [Test]
    public async Task Where_the_vault_wont_open_a_tree_in_words_goes_on_in_words_and_says_so()
    {
        var (home, file) = (await HomeAsync("home"), NewFile());

        var run = await RunAsync(LearnText(file), home with { Passphrase = _ => ValueTask.FromResult("wrong") });

        await Assert.That(ClassIn(run)).IsEqualTo("Science");
        await Assert.That(run.Notices.Single()).Contains("keeps the words it learns as they are");
        await Assert.That(await File.ReadAllTextAsync(file)).Contains("gravity");
    }

    [Test]
    public async Task A_passphrase_that_wasnt_given_before_the_start_isnt_asked_for_again()
    {
        var home = await HomeAsync("home");
        var asked = 0;
        await using var vault = new SecretStoreProvider(home with { Passphrase = _ => { asked++; return ValueTask.FromResult("wrong"); } });

        await vault.OpenForOwnKeysAsync(attempts: 3);
        await Assert.That(asked).IsEqualTo(3);
        await Assert.ThrowsAsync<SecretUnavailableException>(async () => await vault.For(Asker("Meep2.Modules")).OwnKeyAsync("tree words", CancellationToken.None));
        await Assert.That(asked).IsEqualTo(3);
    }

    private static SecretAsker Asker(string plugin) => new("newsletter", PipelineCredential.Owner("the test's own"), new ModuleInfo(1, "Learn", null)) { Plugin = plugin };

    [Test]
    public async Task Each_plugin_and_purpose_has_a_key_of_its_own_that_no_secrets_list_shows()
    {
        var home = await HomeAsync("home");
        async Task<string> KeyAsync(string plugin, string purpose)
        {
            await using var vault = new SecretStoreProvider(home);
            return Convert.ToHexString((await vault.For(Asker(plugin)).OwnKeyAsync(purpose, CancellationToken.None)).Bytes);
        }

        var words = await KeyAsync("Meep2.Modules", "tree words");
        await Assert.That(words.Length).IsEqualTo(OwnKey.Size * 2);
        await Assert.That(await KeyAsync("Meep2.Modules", "tree words")).IsEqualTo(words);
        await Assert.That(await KeyAsync("Meep.Agents", "tree words")).IsNotEqualTo(words);
        await Assert.That(await KeyAsync("Meep2.Modules", "something else")).IsNotEqualTo(words);

        await using var store = await SecretStore.OpenAsync(home);
        await Assert.That(await store.ListAsync()).IsEmpty();
        await Assert.That(await store.HasOwnKeyAsync()).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(home.File)).DoesNotContain(words);

        // With no vault there's none, and none is made.
        await using var bare = new SecretStoreProvider(await HomeAsync("none", vault: false));
        await Assert.That((await bare.For(Asker("Meep2.Modules")).OwnKeyAsync("tree words", CancellationToken.None)).IsNone).IsTrue();
    }

    [Test]
    public async Task Two_processes_asking_for_the_first_key_at_once_get_the_same_one()
    {
        var home = await HomeAsync("home");
        var keys = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var vault = new SecretStoreProvider(home);
            return Convert.ToHexString((await vault.For(Asker("Meep2.Modules")).OwnKeyAsync("tree words", CancellationToken.None)).Bytes);
        }));
        await Assert.That(keys.Distinct().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task A_merged_tree_keeps_words_and_a_hashed_file_isnt_words_it_can_take_in()
    {
        var merged = BayesTree.Merged(ModuleState.InMemory().Counters<string>("tree:topics"), "topics");
        merged.Learn("Science", "gravity waves");
        await Assert.That(merged.KeepWords(Hash(1))).IsEqualTo(WordsKept.AsOffered);
        await Assert.That(merged.IsHashed).IsFalse();
        await Assert.That(merged.Scores("gravity")).IsNotEmpty();

        var file = BayesTree.Open(NewFile());
        file.KeepWords(Hash(1));
        file.Learn("Science", "gravity waves");
        await file.SaveAsync();
        await Assert.That(BayesTree.LoadFrom(file.Path).IsHashed).IsTrue();
    }

    [Test]
    public async Task The_vault_is_opened_before_a_pipeline_that_learns_starts_and_one_that_wont_open_doesnt_stop_it()
    {
        var home = await HomeAsync("home");
        var asked = 0;
        await using var vault = new SecretStoreProvider(home with { Passphrase = _ => { asked++; return ValueTask.FromResult("wrong"); } });

        var quiet = await HostStartingTests.HostAsync("Quiet", VaultBeforeStart.Opening(vault, attempts: 1));
        await Assert.That(asked).IsEqualTo(0);
        var learning = await HostStartingTests.HostAsync($"Quiet\n    Learn \"topics\" class=\"Science\" file=\"{NewFile()}\"", VaultBeforeStart.Opening(vault, attempts: 1));

        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(quiet.Errors.Concat(learning.Errors)).IsEmpty();
    }
}
