using System.Globalization;
using System.Text;
using System.Text.Json;
using Meep2.SDK.Messages;
using Meep2.SDK.State;

namespace Meep2.Modules;

/// <summary>
/// A naive Bayes classifier that <see cref="Learn"/> trains, <see cref="Classify"/> reads and <see cref="Forget"/>
/// clears. A tree is known by the file it's saved in, so modules that name the same file share one tree.
/// </summary>
/// <remarks>
/// <para>
/// It's a multinomial classifier over words: for each class it counts the documents it has learned and how often
/// each word appeared in them. A document's score for a class is the class's share of the documents times the
/// chance of each of its words appearing in that class, with add-one (Laplace) smoothing so a word never seen in a
/// class doesn't rule the class out. Scores are worked out as logarithms, so long documents don't underflow, then
/// turned into probabilities that add up to 1 across the classes compared.
/// </para>
/// <para>
/// Learn, Classify and Forget find a tree's file with <see cref="PathFor"/>: a tree belongs to its pipeline, unless
/// its name starts with <c>shared:</c> (Q143). A tree is loaded from its file the first time it's opened, if the file
/// is there, and saved by <see cref="SaveAsync"/> (Q142).
/// </para>
/// <para>
/// Modules hold a tree while they use it (<see cref="Hold"/>). When the last lets go, the tree is saved, if
/// a module that saves it has held it, and dropped from memory (M2), so a daemon that has run many pipelines doesn't
/// keep all their vocabularies. A tree kept only in memory (<c>save-every=0</c>) is gone once nothing holds it.
/// </para>
/// <para>
/// On a machine that has a vault, the modules have a tree keep its words hashed with a key from there
/// (<see cref="WordHash"/>), so its file alone doesn't show them (sensitivity.md, Q935). The answers are the same.
/// </para>
/// <para>Safe to use from several threads: each tree takes a lock while it learns, classifies or saves.</para>
/// </remarks>
public sealed class BayesTree
{
    /// <summary>The prefix that makes a tree shared by every pipeline, as in <c>shared:topics</c>.</summary>
    public const string SharedPrefix = "shared:";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly Dictionary<string, ClassCounts> _classes = new(StringComparer.Ordinal);

    // How many classes each word has appeared in, so the vocabulary's size is known without counting it each time.
    private readonly Dictionary<string, int> _vocabulary = new(StringComparer.Ordinal);

    // How _classes and _vocabulary keep their words.
    private WordHash _hash = WordHash.None;

    // Documents learned, or classes forgotten, since the tree was last saved.
    private int _unsaved;

    private BayesTree(string path) => Path = path;

    // In a merged pipeline, the counts this tree is kept in, in the pipeline's state (merging.md, Q597): one counter for
    // each word in each class, and one for each class's documents. Null for a tree kept in its file.
    private StateCounters<string>? _counts;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StateCounters<string>, BayesTree> s_backed = [];

    // Between a class and a word in a counter's key; a class's documents are counted under the class and this alone, and
    // how many of them its name came from at each level, under the class, two of these and the level's name (Q934).
    private const char Between = '\u001F';

    /// <summary>Whether it's kept as merged counters in a pipeline's state, rather than in its file.</summary>
    public bool IsMerged => _counts is not null;

    /// <summary>Whether its words are kept hashed.</summary>
    public bool IsHashed
    {
        get
        {
            lock (_lock)
                return !_hash.IsNone;
        }
    }

    /// <summary>
    /// The tree kept in <paramref name="counts"/>, a merged pipeline's counters (merging.md, Q597): made from them the
    /// first time, and the same tree after that. What other daemons learned is merged into it as it comes.
    /// </summary>
    /// <param name="counts">The counters, from the pipeline's shared state.</param>
    /// <param name="name">How the tree is known, for messages.</param>
    public static BayesTree Merged(StateCounters<string> counts, string name)
    {
        ArgumentNullException.ThrowIfNull(counts);
        lock (s_backed)
        {
            if (s_backed.TryGetValue(counts, out var made))
                return made;
            var tree = new BayesTree(name) { _counts = counts };
            foreach (var (key, value) in counts)
                tree.Apply(key, value);
            counts.Merged = (key, before, after) => tree.Apply(key, after - before);
            s_backed.Add(counts, tree);
            return tree;
        }
    }

    /// <summary>
    /// Takes in what a tree saved in a file had learned, as this daemon's own counts, for a merged tree that has none
    /// yet (Q597). Returns how many documents it took.
    /// </summary>
    internal long TakeIn(BayesTree saved)
    {
        if (_counts is not { } counts)
            throw new InvalidOperationException("Only a merged tree takes in a file's counts.");
        long documents = 0;
        List<KeyValuePair<string, SavedClass>> classes;
        lock (saved._lock)
            classes = [.. saved.Snapshot().Classes];
        foreach (var (name, learned) in classes)
        {
            Count(counts, name, "", learned.Documents);
            foreach (var (word, count) in learned.Words)
                Count(counts, name, word, count);
            if (learned.NameFrom is { } level)
                Count(counts, name, Between + level, 1);
            documents += learned.Documents;
        }
        return documents;
    }

    // Adds to a merged tree's counter, then to its totals, without holding the tree's lock while the counters' is taken.
    private void Count(StateCounters<string> counts, string @class, string word, long amount)
    {
        if (amount == 0)
            return;
        counts.Add(@class + Between + word, amount);
        Apply(@class + Between + word, amount);
    }

    // A merged tree's counter changed by delta: its class's totals follow.
    private void Apply(string key, long delta)
    {
        if (delta == 0)
            return;
        var at = key.IndexOf(Between, StringComparison.Ordinal);
        if (at <= 0)
            return;
        var @class = key[..at];
        var word = key[(at + 1)..];
        lock (_lock)
        {
            if (!_classes.TryGetValue(@class, out var counts))
                _classes.Add(@class, counts = new ClassCounts());
            if (word.Length == 0)
            {
                counts.Documents += delta;
            }
            else if (word[0] == Between)
            {
                var level = Level(word[1..]);
                counts.NamedFrom[level] = counts.NamedFrom.GetValueOrDefault(level) + delta;
            }
            else
            {
                var before = counts.Words.GetValueOrDefault(word);
                var after = before + delta;
                counts.TotalWords += delta;
                if (after == 0)
                {
                    counts.Words.Remove(word);
                    if (before != 0 && --_vocabulary[word] == 0)
                        _vocabulary.Remove(word);
                }
                else
                {
                    if (before == 0)
                        _vocabulary[word] = _vocabulary.GetValueOrDefault(word) + 1;
                    counts.Words[word] = after;
                }
            }
            if (counts.Documents == 0 && counts.Words.Count == 0)
                _classes.Remove(@class);
        }
    }

    /// <summary>
    /// Has the tree keep its words as <paramref name="offered"/> does from now on, if it can: one that has none yet does,
    /// and one that keeps them as they are hashes them. Hashes can't be turned back, or made again with another key. A
    /// merged tree keeps words as they are, since the daemons it merges with have keys of their own.
    /// </summary>
    internal WordsKept KeepWords(WordHash offered)
    {
        if (IsMerged)
            return WordsKept.AsOffered;
        lock (_lock)
        {
            if (_classes.Count == 0 || _hash.Id == offered.Id)
            {
                _hash = offered;
                return WordsKept.AsOffered;
            }
            if (!_hash.IsNone)
                return offered.IsNone ? WordsKept.NeedKey : WordsKept.NeedAnotherKey;
            _hash = offered;
            _vocabulary.Clear();
            foreach (var counts in _classes.Values)
            {
                List<KeyValuePair<string, long>> words = [.. counts.Words];
                counts.Words.Clear();
                counts.TotalWords = 0;
                foreach (var (word, count) in words)
                    Add(counts, offered.Of(word), count);
            }
            _unsaved++;
            return WordsKept.HashedNow;
        }
    }

    /// <summary>The file the tree is saved in, which is also how it's known.</summary>
    public string Path { get; }

    /// <summary>
    /// How many documents have been learned, or classes forgotten, since the tree was last saved or loaded, with one more if
    /// its words have been hashed since.
    /// </summary>
    public int Unsaved
    {
        get
        {
            lock (_lock)
                return _unsaved;
        }
    }

    /// <summary>The classes the tree has learned, and how many documents it has learned for each.</summary>
    public IReadOnlyDictionary<string, long> Classes
    {
        get
        {
            lock (_lock)
                return _classes.ToDictionary(c => c.Key, c => c.Value.Documents, StringComparer.Ordinal);
        }
    }

    /// <summary>Meep's own folder for trees: <c>trees</c> in <c>MEEP_HOME</c>, or in <c>~/.meep</c>.</summary>
    public static string DefaultFolder =>
        System.IO.Path.Combine(
            Environment.GetEnvironmentVariable("MEEP_HOME") is { Length: > 0 } home
                ? home
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".meep"),
            "trees");

    /// <summary>
    /// The file for a tree that's named in a pipeline: <c>&lt;pipeline&gt;_&lt;tree&gt;.json</c> in
    /// <paramref name="folder"/>, or <c>shared_&lt;tree&gt;.json</c> for a name starting with <c>shared:</c>.
    /// Characters that can't be in a file's name become <c>_</c>.
    /// </summary>
    public static string PathFor(string pipeline, string tree, string? folder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeline);
        ArgumentException.ThrowIfNullOrWhiteSpace(tree);
        var name = tree.StartsWith(SharedPrefix, StringComparison.Ordinal)
            ? $"shared_{tree[SharedPrefix.Length..]}"
            : $"{pipeline}_{tree}";
        return System.IO.Path.Combine(folder ?? DefaultFolder, SafeFileName(name) + ".json");
    }

    /// <summary>
    /// The tree saved in this file. The first time it's asked for, it's loaded from the file if the file is there,
    /// and is otherwise empty.
    /// </summary>
    /// <exception cref="IOException">The file is there but couldn't be read.</exception>
    /// <exception cref="JsonException">The file isn't a saved tree.</exception>
    /// <remarks>
    /// A tree opened this way stays in memory for the life of the process, as for tests and tools. One whose words are
    /// hashed can be counted and forgotten without its key, but it can't learn or score.
    /// </remarks>
    public static BayesTree Open(string path) => TreeStore.Open(path);

    /// <summary>
    /// Holds the tree saved in this file while a module uses it, loading it the first time, as <see cref="Open"/>
    /// does. Disposing the hold lets go of it; the last to let go saves the tree, if <paramref name="saves"/> was true
    /// for any of them, and drops it from memory.
    /// </summary>
    /// <exception cref="IOException">The file is there but couldn't be read.</exception>
    /// <exception cref="JsonException">The file isn't a saved tree.</exception>
    public static TreeHold Hold(string path, bool saves) => TreeStore.Hold(path, saves);

    /// <summary>Whether the tree saved in this file is in memory now, for tests.</summary>
    internal static bool IsInMemory(string path) => TreeStore.IsInMemory(path);

    /// <summary>The tree saved in a file, which is a full path, loaded from it if it's there, and otherwise empty.</summary>
    internal static BayesTree LoadFrom(string path)
    {
        var loaded = new BayesTree(path);
        if (File.Exists(path))
            loaded.Load(File.ReadAllText(path));
        return loaded;
    }

    /// <summary>A module's hold on a tree, which <see cref="Hold"/> gives. Dispose it to let go.</summary>
    public sealed class TreeHold : IAsyncDisposable
    {
        private int _released;

        internal TreeHold(BayesTree tree) => Tree = tree;

        /// <summary>The tree held.</summary>
        public BayesTree Tree { get; }

        /// <summary>Lets go of the tree, once.</summary>
        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _released, 1) == 0 ? TreeStore.LetGoAsync(Tree) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Says that something this sensitive is about to be learned, so that where it's kept in a pipeline's state, that's
    /// known to be as sensitive (sensitivity.md, Q951). A tree's own file is marked by the person, with <c>meep mark</c>.
    /// </summary>
    public void Holds(Sensitivity level) => _counts?.Holds(level);

    /// <summary>Learns that <paramref name="text"/> belongs to <paramref name="class"/>.</summary>
    /// <param name="class">The class.</param>
    /// <param name="text">The text.</param>
    /// <param name="nameFrom">
    /// How sensitive the message the class's name came from was, which the tree remembers, since classifying a message
    /// gives the name back (sensitivity.md, Q934); unmarked for a class the pipeline wrote.
    /// </param>
    /// <returns>False if the text has no words, so there was nothing to learn.</returns>
    public bool Learn(string @class, string text, Sensitivity nameFrom = Sensitivity.Unmarked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(@class);
        ArgumentNullException.ThrowIfNull(text);
        var words = Count(text);
        if (words.Count == 0)
            return false;

        if (_counts is { } merged)
        {
            Count(merged, @class, "", 1);
            foreach (var (word, count) in words)
                Count(merged, @class, word, count);
            if (nameFrom > Sensitivity.Unmarked && LevelOf([@class]) < nameFrom)
                Count(merged, @class, Between + SensitivityLevels.NameOf(nameFrom), 1);
            return true;
        }

        lock (_lock)
        {
            if (!_classes.TryGetValue(@class, out var counts))
                _classes.Add(@class, counts = new ClassCounts());
            counts.Documents++;
            if (nameFrom > Sensitivity.Unmarked)
                counts.NamedFrom[nameFrom] = counts.NamedFrom.GetValueOrDefault(nameFrom) + 1;
            foreach (var (word, count) in words)
                Add(counts, _hash.Of(word), count);
            _unsaved++;
        }
        return true;
    }

    /// <summary>
    /// How sensitive it is to name these classes: the highest level of the messages their names came from, or unmarked for
    /// ones a pipeline wrote (sensitivity.md, Q934).
    /// </summary>
    public Sensitivity LevelOf(IEnumerable<string> classes)
    {
        ArgumentNullException.ThrowIfNull(classes);
        lock (_lock)
            return classes.Aggregate(Sensitivity.Unmarked, (highest, name) => _classes.TryGetValue(name, out var counts) ? SensitivityLevels.Highest(highest, counts.NameLevel) : highest);
    }

    /// <summary>Forgets one class, or everything when <paramref name="class"/> is null.</summary>
    /// <returns>False if there was nothing to forget.</returns>
    public bool Forget(string? @class = null)
    {
        if (_counts is { } merged)
        {
            // What this daemon has seen of the class is taken away; what another learned meanwhile stays (Q597).
            List<string> keys;
            lock (_lock)
            {
                var classes = @class is null ? [.. _classes.Keys] : _classes.ContainsKey(@class) ? [@class] : new List<string>();
                keys = [.. classes.SelectMany(c => _classes[c].Words.Keys
                    .Concat(_classes[c].NamedFrom.Keys.Select(level => Between + SensitivityLevels.NameOf(level)))
                    .Select(w => c + Between + w)
                    .Prepend(c + Between))];
            }
            if (keys.Count == 0)
                return false;
            foreach (var key in keys)
                Apply(key, -merged.Reset(key));
            return true;
        }
        lock (_lock)
        {
            if (@class is null)
            {
                if (_classes.Count == 0)
                    return false;
                _classes.Clear();
                _vocabulary.Clear();
            }
            else
            {
                if (!_classes.Remove(@class, out var counts))
                    return false;
                foreach (var word in counts.Words.Keys)
                {
                    if (--_vocabulary[word] == 0)
                        _vocabulary.Remove(word);
                }
            }
            _unsaved++;
            return true;
        }
    }

    /// <summary>
    /// Works out how likely <paramref name="text"/> is to belong to each class that has learned at least
    /// <paramref name="minTraining"/> documents.
    /// </summary>
    /// <param name="text">The text to classify.</param>
    /// <param name="minTraining">How many documents a class must have learned to be considered.</param>
    /// <param name="against">
    /// Classes to score the others against, as a spam filter scores spam against ham (Q147). With them, each other
    /// class is scored against these classes only, not against each other, and these classes aren't scored
    /// themselves. A class named here that the tree hasn't learned enough of is left out.
    /// </param>
    /// <returns>
    /// Each class's probability, highest first; empty if no class could be scored. Without <paramref name="against"/>
    /// they add up to 1, and with only one class its probability is always 1.
    /// </returns>
    public IReadOnlyList<KeyValuePair<string, double>> Scores(string text, int minTraining = 1, IReadOnlyCollection<string>? against = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = Count(text);
        Dictionary<string, double> logs;

        lock (_lock)
        {
            double vocabulary = _vocabulary.Count;
            // Words the tree has never seen say nothing about any class, so they're left out.
            var known = new List<KeyValuePair<string, int>>(words.Count);
            foreach (var (word, count) in words)
            {
                var kept = _hash.Of(word);
                if (_vocabulary.ContainsKey(kept))
                    known.Add(new(kept, count));
            }
            logs = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (name, counts) in _classes)
            {
                if (counts.Documents < Math.Max(1, minTraining))
                    continue;

                // The prior is left as a document count; dividing by the total would cancel out below.
                var score = Math.Log(counts.Documents);
                var denominator = Math.Log(counts.TotalWords + vocabulary);
                foreach (var (word, count) in known)
                    score += count * (Math.Log(counts.Words.GetValueOrDefault(word) + 1) - denominator);
                logs.Add(name, score);
            }
        }

        List<KeyValuePair<string, double>> scores;
        if (against is null || against.Count == 0)
        {
            scores = [.. Probabilities(logs)];
        }
        else
        {
            var opponents = logs.Where(l => against.Contains(l.Key)).ToList();
            if (opponents.Count == 0)
                return [];
            scores = [];
            foreach (var candidate in logs.Where(l => !against.Contains(l.Key)))
            {
                var probability = Probabilities([candidate, .. opponents]).First(p => p.Key == candidate.Key).Value;
                scores.Add(new(candidate.Key, probability));
            }
        }

        return [.. scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Saves the tree to its file, or deletes the file if the tree is empty, then counts it as saved. The file is
    /// written whole and then moved into place, so a reader never sees half of it.
    /// </summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        if (_counts is not null)
            return; // the pipeline's state saves it
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedTree snapshot;
            int unsaved;
            lock (_lock)
            {
                unsaved = _unsaved;
                snapshot = Snapshot();
            }

            if (snapshot.Classes.Count == 0)
            {
                File.Delete(Path);
            }
            else
            {
                // Meep's own folder for trees is kept to you, and so is each tree's file, since trees hold the words
                // they learned (S7). A folder named with file= is made as usual.
                var folder = System.IO.Path.GetDirectoryName(Path)!;
                if (System.IO.Path.GetFullPath(folder) == System.IO.Path.GetFullPath(DefaultFolder))
                    Meep2.Shared.PrivateFolders.Create(folder);
                else
                    Directory.CreateDirectory(folder);
                var temporary = Path + ".saving";
                var stream = new FileStream(temporary, Meep2.Shared.PrivateFolders.NewFile(FileMode.Create));
                await using (stream.ConfigureAwait(false))
                    await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(snapshot, TreeJson.Default.SavedTree), cancellationToken).ConfigureAwait(false);
                File.Move(temporary, Path, overwrite: true);
            }

            lock (_lock)
                _unsaved -= unsaved;
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>
    /// Splits text into words: runs of letters and digits, lower-cased, keeping apostrophes inside a word
    /// ("don't"). Words of one character are left out.
    /// </summary>
    public static IEnumerable<string> Words(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var word = new StringBuilder();
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            if (char.IsLetterOrDigit(c))
            {
                word.Append(char.ToLower(c, CultureInfo.InvariantCulture));
            }
            else if (c is '\'' or '’' && word.Length > 0 && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]))
            {
                word.Append('\'');
            }
            else if (word.Length > 0)
            {
                if (word.Length > 1)
                    yield return word.ToString();
                word.Clear();
            }
        }
    }

    // Turns logarithms into probabilities that add up to 1, subtracting the highest first so Exp doesn't underflow.
    private static IEnumerable<KeyValuePair<string, double>> Probabilities(IEnumerable<KeyValuePair<string, double>> logs)
    {
        var list = logs.ToList();
        if (list.Count == 0)
            return [];
        var highest = list.Max(l => l.Value);
        var total = list.Sum(l => Math.Exp(l.Value - highest));
        return list.Select(l => new KeyValuePair<string, double>(l.Key, Math.Exp(l.Value - highest) / total));
    }

    // A level by name. One this Meep doesn't know, from a newer one, is taken as the highest.
    private static Sensitivity Level(string name) =>
        Enum.TryParse<Sensitivity>(name, ignoreCase: true, out var level) && Enum.IsDefined(level) ? level : Sensitivity.Grave;

    // The tree as it's saved, in the lock.
    private SavedTree Snapshot() => new(_classes.ToDictionary(
        c => c.Key,
        c => new SavedClass(c.Value.Documents, new Dictionary<string, long>(c.Value.Words, StringComparer.Ordinal))
        {
            NameFrom = c.Value.NameLevel > Sensitivity.Unmarked ? SensitivityLevels.NameOf(c.Value.NameLevel) : null,
        },
        StringComparer.Ordinal))
    {
        HashedWith = _hash.IsNone ? null : _hash.Id,
    };

    private void Load(string json)
    {
        var saved = JsonSerializer.Deserialize(json, TreeJson.Default.SavedTree)
            ?? throw new JsonException($"{Path} doesn't hold a classification tree.");
        if (saved.HashedWith is { Length: > 0 } key)
            _hash = WordHash.Missing(key);
        foreach (var (name, savedClass) in saved.Classes)
        {
            var counts = new ClassCounts { Documents = savedClass.Documents };
            foreach (var (word, count) in savedClass.Words)
                Add(counts, word, count);
            if (savedClass.NameFrom is { } level)
                counts.NamedFrom[Level(level)] = 1;
            _classes.Add(name, counts);
        }
    }

    private void Add(ClassCounts counts, string word, long count)
    {
        if (!counts.Words.TryGetValue(word, out var before))
            _vocabulary[word] = _vocabulary.GetValueOrDefault(word) + 1;
        counts.Words[word] = before + count;
        counts.TotalWords += count;
    }

    private static Dictionary<string, int> Count(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var word in Words(text))
            counts[word] = counts.GetValueOrDefault(word) + 1;
        return counts;
    }

    private static string SafeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var safe = new StringBuilder(name.Length);
        foreach (var c in name)
            safe.Append(Array.IndexOf(invalid, c) >= 0 || c is ':' or '/' or '\\' ? '_' : c);
        return safe.ToString();
    }

    private sealed class ClassCounts
    {
        public long Documents;
        public long TotalWords;
        public readonly Dictionary<string, long> Words = new(StringComparer.Ordinal);

        // How many of its documents gave it its name at each level above unmarked.
        public readonly Dictionary<Sensitivity, long> NamedFrom = [];

        public Sensitivity NameLevel =>
            NamedFrom.Where(l => l.Value > 0).Aggregate(Sensitivity.Unmarked, (highest, l) => SensitivityLevels.Highest(highest, l.Key));
    }
}
