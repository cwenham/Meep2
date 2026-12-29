using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Xml.XPath;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>
/// Reads a message's text as XML and emits an <see cref="XmlNode"/> for each node an XPath 1.0 query finds, or one with
/// the value of a query that gives a number, text, or true or false. In Meeplang: <c>Extract xpath="/rss/channel/item"</c>,
/// with <c>namespaces="a=http://www.w3.org/2005/Atom"</c> for prefixes (extract.md, Q660). DTDs are refused and nothing
/// outside the text is fetched, so a document can't read files or grow without end (Q661).
/// </summary>
[Verb("Extract", Inflection = "XPath")]
[Emits(typeof(XmlNode))]
[Sensitivity(Sensitivity.Benign)]
public sealed class ExtractXml(ExtractXmlParameters parameters) : AInflection<IHasText>
{
    private bool _hinted;

    /// <summary>Settings that read XML safely: no DTDs, nothing fetched from outside, and at most so many characters (0 for no limit).</summary>
    public static XmlReaderSettings SafeSettings(long maxCharacters) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = maxCharacters,
        MaxCharactersFromEntities = 1024,
        IgnoreProcessingInstructions = true,
    };

    /// <inheritdoc/>
    protected override async ValueTask HandleAsync(IHasText message, ModuleContext context, CancellationToken cancellationToken)
    {
        if (ExtractText.Of(ExtractText.Source(message, parameters.From)) is not { } text)
            return;
        if (text.Length > parameters.MaxSize)
        {
            context.EmitError($"Extract won't read XML of {text.Length:N0} characters, more than max-size={parameters.MaxSize:N0}. Set max-size= higher to read it.");
            return;
        }

        XPathNavigator document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text.ToString()), SafeSettings(parameters.MaxSize));
            document = new XPathDocument(reader).CreateNavigator();
        }
        catch (XmlException exception)
        {
            var why = exception.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)
                ? "it has a DTD, which Extract refuses, since a DTD's entities can read files or grow without end"
                : exception.Message;
            context.EmitError($"Extract needs XML for xpath=, but couldn't read it: {why}", exception);
            return;
        }

        var query = parameters.Xpath.Expression.Clone();
        if (parameters.Namespaces is { } namespaces)
            query.SetContext(namespaces.Manager(document.NameTable));
        try
        {
            if (query.ReturnType != XPathResultType.NodeSet)
            {
                await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                context.Emit(new XmlNode(document.Evaluate(query)));
                return;
            }
            var nodes = document.Select(query);
            var index = 0L;
            while (nodes.MoveNext())
            {
                await context.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                context.Emit(new XmlNode(nodes.Current!, index++));
            }
            if (index == 0)
                HintAtNamespace(document, context);
        }
        catch (XPathException exception)
        {
            var hint = exception.Message.Contains("prefix", StringComparison.OrdinalIgnoreCase)
                ? " Give each prefix with namespaces=, as in namespaces=\"a=http://www.w3.org/2005/Atom\"."
                : "";
            context.EmitError($"Extract's xpath= couldn't be run: {exception.Message}{hint}", exception);
        }
    }

    // The first time a query finds nothing in a document whose elements are in a namespace without a prefix, says how
    // to reach them, since XPath 1.0 matches them only with one (Q660).
    private void HintAtNamespace(XPathNavigator document, ModuleContext context)
    {
        if (_hinted)
            return;
        var root = document.Clone();
        if (!root.MoveToFirstChild() || root.NodeType != XPathNodeType.Element || root.NamespaceURI.Length == 0 || root.Prefix.Length > 0)
            return;
        if (parameters.Namespaces?.Has(root.NamespaceURI) == true)
            return;
        _hinted = true;
        context.Notice(
            $"Extract's xpath=\"{parameters.Xpath}\" found nothing. The document's elements are in the namespace {root.NamespaceURI}, "
            + $"which XPath reaches only with a prefix: add namespaces=\"x={root.NamespaceURI}\" and write x: before each name, as in /x:{root.LocalName}.");
    }
}

/// <summary>Parameters for <see cref="ExtractXml"/>.</summary>
public sealed record ExtractXmlParameters
{
    /// <summary>The XPath 1.0 query, such as <c>/rss/channel/item</c> or <c>count(//item)</c>.</summary>
    // Named Xpath rather than XPath, so it's written xpath= rather than x-path=.
    public required XPathQuery Xpath { get; init; }

    /// <summary>The prefixes the query uses, each with its namespace, separated by spaces: <c>"a=http://www.w3.org/2005/Atom"</c>.</summary>
    public XmlPrefixes? Namespaces { get; init; }

    /// <summary>The longest document it reads, in characters. 16 MB unless set (Q661).</summary>
    public long MaxSize
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxSize), "max-size= must be at least 1 character.");
    } = 16 * 1024 * 1024;

    /// <summary>What to read instead of the message's own text, worked out for each message, as <c>from=msg.body</c>.</summary>
    public Computed<object?>? From { get; init; }
}

/// <summary>An XPath 1.0 query, compiled when the pipeline loads so a mistake in it is reported there.</summary>
public sealed record XPathQuery : IParsable<XPathQuery>
{
    private XPathQuery(string text, XPathExpression expression)
    {
        Text = text;
        Expression = expression;
    }

    /// <summary>The query as written.</summary>
    public string Text { get; }

    /// <summary>The compiled query; clone it before giving it namespaces.</summary>
    public XPathExpression Expression { get; }

    /// <summary>Reads a query, refusing one .NET can't.</summary>
    public static XPathQuery Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        try
        {
            return new XPathQuery(s, XPathExpression.Compile(s));
        }
        catch (XPathException exception)
        {
            throw new FormatException($"xpath= isn't an XPath 1.0 query .NET can read: {exception.Message}", exception);
        }
    }

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out XPathQuery result)
    {
        try
        {
            result = s is null ? null : Parse(s, provider);
        }
        catch (FormatException)
        {
            result = null;
        }
        return result is not null;
    }

    /// <summary>The query as written.</summary>
    public override string ToString() => Text;
}

/// <summary>Prefixes for XML namespaces, as <c>namespaces="a=http://www.w3.org/2005/Atom b=…"</c> gives them.</summary>
public sealed record XmlPrefixes : IParsable<XmlPrefixes>
{
    private readonly IReadOnlyDictionary<string, string> _byPrefix;

    private XmlPrefixes(IReadOnlyDictionary<string, string> byPrefix) => _byPrefix = byPrefix;

    /// <summary>A manager that resolves the prefixes, for a document's names.</summary>
    public XmlNamespaceManager Manager(XmlNameTable names)
    {
        var manager = new XmlNamespaceManager(names);
        foreach (var (prefix, uri) in _byPrefix)
            manager.AddNamespace(prefix, uri);
        return manager;
    }

    /// <summary>Whether a namespace has a prefix here.</summary>
    public bool Has(string uri) => _byPrefix.Values.Contains(uri, StringComparer.Ordinal);

    /// <summary>Reads <c>prefix=uri</c> pairs separated by spaces.</summary>
    public static XmlPrefixes Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        var byPrefix = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var prefix = equals > 0 ? pair[..equals] : "";
            if (equals <= 0 || equals == pair.Length - 1 || !IsName(prefix))
                throw new FormatException($"namespaces= takes prefix=namespace pairs separated by spaces, as in namespaces=\"a=http://www.w3.org/2005/Atom\", not {pair}.");
            if (!byPrefix.TryAdd(prefix, pair[(equals + 1)..]))
                throw new FormatException($"namespaces= gives the prefix {prefix} twice.");
        }
        if (byPrefix.Count == 0)
            throw new FormatException("namespaces= needs at least one prefix=namespace pair, as in namespaces=\"a=http://www.w3.org/2005/Atom\".");
        return new XmlPrefixes(byPrefix);
    }

    /// <inheritdoc/>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out XmlPrefixes result)
    {
        try
        {
            result = s is null ? null : Parse(s, provider);
        }
        catch (FormatException)
        {
            result = null;
        }
        return result is not null;
    }

    /// <summary>The pairs, as written.</summary>
    public override string ToString() => string.Join(' ', _byPrefix.Select(p => $"{p.Key}={p.Value}"));

    private static bool IsName(string prefix)
    {
        try
        {
            return XmlConvert.VerifyNCName(prefix) == prefix;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
