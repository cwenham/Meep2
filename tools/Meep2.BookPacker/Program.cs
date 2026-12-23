using Meep2.Codec.Books;

// Packs each book source given into a .book file of the same name in the output folder:
//   Meep2.BookPacker <output folder> <source.tsv>...
if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: Meep2.BookPacker <output folder> <source.tsv>...");
    return 2;
}
Directory.CreateDirectory(args[0]);
foreach (var source in args.Skip(1))
{
    try
    {
        using var reader = File.OpenText(source);
        var (header, rows) = BookSource.Read(reader);
        var target = Path.Combine(args[0], Path.GetFileNameWithoutExtension(source) + ".book");
        using var output = File.Create(target);
        BookFile.Write(output, header, rows);
    }
    catch (FormatException exception)
    {
        Console.Error.WriteLine($"{source}: error: {exception.Message}");
        return 1;
    }
}
return 0;
