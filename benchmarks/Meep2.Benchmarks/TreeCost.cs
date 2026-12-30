using System.Diagnostics;
using Meep2.Modules;
using Meep2.SDK.Secrets;

namespace Meep2.Benchmarks;

/// <summary>
/// What hashing the words in a classification tree costs (sensitivity.md, Q935): learning and classifying texts of made-up
/// words, used about as unevenly as people use real ones, with the words kept as they are and hashed. The two take turns,
/// so that a machine that slows down slows both, and each figure is the median of the rounds.
/// </summary>
internal static class TreeCost
{
    private const int Classes = 4;

    public static int Run(string[] args)
    {
        int Setting(string name, int usual) => Array.IndexOf(args, name) is var at and >= 0 ? int.Parse(args[at + 1], System.Globalization.CultureInfo.InvariantCulture) : usual;
        var (messages, words, rounds) = (Setting("--messages", 2_000), Setting("--words", 200), Setting("--rounds", 7));
        var texts = Texts(messages, words);
        var hash = WordHash.With(new OwnKey([.. Enumerable.Range(1, OwnKey.Size).Select(i => (byte)i)]));

        var learning = new[] { new List<double>(), new List<double>() };
        var classifying = new[] { new List<double>(), new List<double>() };
        var folder = Directory.CreateTempSubdirectory("meep-trees-");
        try
        {
            var trees = new BayesTree[2];
            for (var round = -1; round < rounds; round++) // the first only warms up
            {
                for (var which = 0; which < 2; which++)
                {
                    var tree = trees[which] = BayesTree.LoadFrom(Path.Combine(folder.FullName, which == 0 ? "words.json" : "hashed.json"));
                    if (which == 1)
                        tree.KeepWords(hash);
                    var learned = Time(() =>
                    {
                        for (var i = 0; i < texts.Length; i++)
                            tree.Learn($"class {i % Classes}", texts[i]);
                    }, texts.Length);
                    var classified = Time(() =>
                    {
                        foreach (var text in texts)
                            tree.Scores(text);
                    }, texts.Length);
                    if (round >= 0)
                    {
                        learning[which].Add(learned);
                        classifying[which].Add(classified);
                    }
                }
            }
            if (texts.Any(text => !trees[0].Scores(text).SequenceEqual(trees[1].Scores(text))))
                throw new InvalidOperationException("The hashed tree gave another answer.");
            foreach (var tree in trees)
                tree.SaveAsync().GetAwaiter().GetResult();

            Console.WriteLine($"{messages:N0} texts of {words} words, {Classes} classes, median of {rounds} rounds; the answers were the same");
            Console.WriteLine($"{"",-10}{"words",12}{"hashed",12}");
            Console.WriteLine($"{"Learn",-10}{Median(learning[0]),9:0.0} µs{Median(learning[1]),9:0.0} µs");
            Console.WriteLine($"{"Classify",-10}{Median(classifying[0]),9:0.0} µs{Median(classifying[1]),9:0.0} µs");
            Console.WriteLine($"{"File",-10}{new FileInfo(trees[0].Path).Length / 1024.0,9:0} KB{new FileInfo(trees[1].Path).Length / 1024.0,9:0} KB");
            return 0;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static double Time(Action work, int count)
    {
        var started = Stopwatch.GetTimestamp();
        work();
        return Stopwatch.GetElapsedTime(started).TotalMicroseconds / count;
    }

    private static double Median(List<double> figures) => figures.Order().ElementAt(figures.Count / 2);

    // Texts of words made of letters, the same each time, where the word at rank n is used about 1/n as often as the first.
    private static string[] Texts(int count, int words)
    {
        var random = new Random(935);
        var vocabulary = Enumerable.Range(0, 8_000)
            .Select(_ => new string([.. Enumerable.Range(0, random.Next(2, 12)).Select(_ => (char)('a' + random.Next(26)))]))
            .ToArray();
        return [.. Enumerable.Range(0, count).Select(_ => string.Join(' ', Enumerable.Range(0, words)
            .Select(_ => vocabulary[(int)Math.Exp(random.NextDouble() * Math.Log(vocabulary.Length))])))];
    }
}
