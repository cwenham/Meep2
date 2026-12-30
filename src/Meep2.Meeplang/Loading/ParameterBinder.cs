using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Meep2.Meeplang.Compilation;
using Meep2.Meeplang.Parsing;
using Meep2.Meeplang.Syntax;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Meeplang.Loading;

/// <summary>A module's parameters, filled in from its Meeplang line.</summary>
internal sealed class BoundParameters
{
    /// <summary>The parameters record, or null if the module takes none.</summary>
    public object? Value { get; set; }

    /// <summary>Parameters worked out for each message, for checking and for deciding which types skip the module.</summary>
    public List<ICheckedComputed> Computed { get; } = [];

    /// <summary>The scripts its parameters take, whose gates the module carries.</summary>
    public List<ScriptUse> Scripts { get; } = [];

    /// <summary>Modules named by <see cref="ModuleReference"/> parameters, which feed this one.</summary>
    public List<(string Name, SourceSpan Span)> References { get; } = [];

    /// <summary>Its paths to files (<see cref="FilePathAttribute"/>), as written, for the loader to check (Q753).</summary>
    public List<WrittenPath> Paths { get; } = [];

    public bool Failed { get; set; }
}

/// <summary>
/// A path to a file or folder, as a module's line writes it (<see cref="FilePathAttribute"/>).
/// </summary>
/// <param name="Text">The path, or its fixed start, before the first <c>{…}</c> hole that reads the message.</param>
/// <param name="Whole">Whether <paramref name="Text"/> is the whole path, rather than its fixed start.</param>
/// <param name="From">The folder a relative path starts from, when another parameter names it; or null.</param>
/// <param name="Span">Where it's written.</param>
internal sealed record WrittenPath(string Text, bool Whole, string? From, SourceSpan Span);

/// <summary>
/// Fills in a module's parameters record from its value, its <c>name=value</c> parameters and the parameter lines
/// under it. Parameter names match the record's properties ignoring case and hyphens, so <c>max-size</c> sets
/// <c>MaxSize</c>.
/// </summary>
internal sealed class ParameterBinder(CompileScope scope, Diagnostics diagnostics, PipelineSyntax pipeline, ModuleRegistry registry, ScriptCatalog scripts)
{
    private ScriptSettings? _scriptSettings;
    private string _label = "";
    private Book? _book; // the module's book, once its positional value has named one, for where=

    public BoundParameters Bind(ModuleSyntax module, ModuleRegistration registration)
    {
        var result = new BoundParameters();
        _book = null;
        var type = registration.ParametersType;
        if (type is null)
        {
            if (module.Positional is not null)
                Error(result, $"{module.Verb} doesn't take a value.", module.Positional.Span);
            foreach (var argument in module.Arguments)
                Error(result, $"{module.Verb} doesn't take any parameters, so {argument.Name} isn't allowed.", argument.NameSpan);
            return result;
        }

        object instance;
        try
        {
            instance = Activator.CreateInstance(type)!;
        }
        catch (MissingMethodException)
        {
            Error(result, $"{module.Verb}'s parameters ({type.Name}) need a public constructor without arguments.", module.VerbSpan);
            return result;
        }

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .ToList();
        var positional = properties.FirstOrDefault(p => p.IsDefined(typeof(PositionalAttribute)));
        var assigned = new HashSet<PropertyInfo>();
        var written = new Dictionary<PropertyInfo, ExpressionSyntax>();

        // A verb that takes a script takes holds=, timeout= and memory= for it too, unless it has parameters of its own
        // by those names (Q352, Q336).
        var arguments = module.Arguments;
        _scriptSettings = null;
        _label = module.Name ?? module.Verb;
        // A verb that takes a template takes timeout= for it (render.md, Q402).
        var settingNames = properties.Any(p => p.PropertyType == typeof(EmbeddedScript)) ? ScriptCatalog.SettingNames
            : properties.Any(p => p.PropertyType == typeof(Template)) ? ["timeout"]
            : null;
        if (settingNames is not null)
        {
            var settings = arguments
                .Where(a => settingNames.Contains(Normalize(a.Name)) && !properties.Any(p => Normalize(p.Name) == Normalize(a.Name)))
                .ToList();
            arguments = [.. arguments.Except(settings)];
            _scriptSettings = scripts.Settings(settings, _label);
            if (_scriptSettings is null)
                result.Failed = true;
        }

        if (module.Positional is { } value)
        {
            if (positional is null)
            {
                Error(result, $"{module.Verb} doesn't take a value straight after its name. Name its parameters instead, as in name=value.", value.Span);
            }
            else
            {
                assigned.Add(positional);
                written[positional] = value;
                Assign(instance, positional, value, result);
            }
        }

        // A record with a NamedValues property takes every name=value it has no property for there, as Insert takes
        // columns (sql.md).
        var named = properties.FirstOrDefault(p => p.PropertyType == typeof(NamedValues));
        var namedValues = new List<NamedValue>();
        foreach (var argument in arguments)
        {
            var property = properties.FirstOrDefault(p => p != named && Normalize(p.Name) == Normalize(argument.Name));
            if (property is null && named is not null && !argument.IsKeyword)
            {
                AddNamedValue(module, argument, properties, namedValues, result);
                continue;
            }
            if (property is null)
            {
                Error(result, $"{module.Verb} has no parameter called {argument.Name}." + Suggestions.For(argument.Name, properties.Select(p => Kebab(p.Name))), argument.NameSpan);
                continue;
            }
            if (!assigned.Add(property))
            {
                Error(result, $"{Kebab(property.Name)} is given more than once.", argument.NameSpan);
                continue;
            }
            written[property] = argument.Value;
            Assign(instance, property, argument.Value, result);
        }

        if (named is not null && namedValues.Count > 0)
        {
            assigned.Add(named);
            named.SetValue(instance, new NamedValues(namedValues));
        }

        foreach (var property in properties.Where(p => p.IsDefined(typeof(RequiredMemberAttribute)) && !assigned.Contains(p)))
        {
            Error(
                result,
                property == positional
                    ? $"{module.Verb} needs a value after its name, for its {Kebab(property.Name)}."
                    : $"{module.Verb} needs {Kebab(property.Name)}=… on its line, or a {Kebab(property.Name)} = … line under it.",
                module.VerbSpan);
        }

        if (!result.Failed && instance is ICheckedParameters checkedParameters)
        {
            if (checkedParameters.WhyNot() is { } why)
                Error(result, $"{module.Verb} {why}.", module.VerbSpan);
            else
            {
                foreach (var warning in checkedParameters.Warnings())
                    diagnostics.Warning(warning, module.VerbSpan);
            }
        }

        if (!result.Failed)
            NotePaths(instance, written, result);
        result.Value = instance;
        return result;
    }

    // One of the values a NamedValues property takes, worked out for each message. A name close to one of the verb's own
    // parameters is likely a typo for it, so it's taken as a value but warned about.
    private void AddNamedValue(ModuleSyntax module, ArgumentSyntax argument, List<PropertyInfo> properties, List<NamedValue> values, BoundParameters result)
    {
        if (values.Any(v => string.Equals(v.Name, argument.Name, StringComparison.OrdinalIgnoreCase)))
        {
            Error(result, $"{argument.Name} is given more than once.", argument.NameSpan);
            return;
        }
        var own = properties.Where(p => p.PropertyType != typeof(NamedValues)).Select(p => Kebab(p.Name)).ToList();
        if (Suggestions.For(argument.Name, own) is { Length: > 0 } suggestion)
            diagnostics.Warning($"{module.Verb} takes {argument.Name} as a value of its own, as it has no parameter of that name.{suggestion}", argument.NameSpan);
        try
        {
            values.Add(new NamedValue(argument.Name, (Computed<object?>)Convert(argument.Value, typeof(Computed<object?>), argument.Name, result)!));
        }
        catch (BindException exception)
        {
            Error(result, exception.Message, exception.Span);
        }
    }

    // Text with holes kept apart as values (TextWithValues): written in the pipeline, its holes are each worked out for a
    // message; anything else that reads the message chooses the whole text.
    private TextWithValues TextWithValuesOf(ExpressionSyntax syntax, string name, BoundParameters result)
    {
        if (syntax is TemplateSyntax template)
        {
            var parts = new List<string>();
            var holes = new List<Computed<object?>>();
            var formats = new List<string?>();
            var text = new StringBuilder();
            foreach (var part in template.Parts)
            {
                switch (part)
                {
                    case TextPart written:
                        text.Append(written.Text);
                        break;
                    case HolePart hole:
                        parts.Add(text.ToString());
                        text.Clear();
                        holes.Add((Computed<object?>)Convert(hole.Expression, typeof(Computed<object?>), name, result)!);
                        formats.Add(hole.Format);
                        break;
                }
            }
            parts.Add(text.ToString());
            return TextWithValues.Written(parts, holes, formats);
        }
        if (ExpressionCompiler.UsesMessage(syntax))
            return TextWithValues.FromMessage((Computed<string>)Convert(syntax, typeof(Computed<string>), name, result)!);
        return ExpressionCompiler.Evaluate(syntax, scope).Value is string constant
            ? TextWithValues.Constant(constant)
            : throw new BindException($"{name} needs text, as in \"SELECT * FROM Orders\".", syntax.Span);
    }

    // Each path to a file its line writes, or the fixed start of one worked out for each message, with the folder a
    // relative one starts from when another parameter names it.
    private static void NotePaths(object instance, Dictionary<PropertyInfo, ExpressionSyntax> written, BoundParameters result)
    {
        foreach (var (property, syntax) in written)
        {
            if (property.GetCustomAttribute<FilePathAttribute>() is not { } path)
                continue;
            var from = path.RelativeTo is { } name ? ConstantText(instance.GetType().GetProperty(name)?.GetValue(instance)) : null;
            if (ConstantText(property.GetValue(instance)) is { } text)
                result.Paths.Add(new WrittenPath(text, true, from, syntax.Span));
            else if (syntax is TemplateSyntax template)
                result.Paths.Add(new WrittenPath(string.Concat(template.Parts.TakeWhile(p => p is TextPart).Cast<TextPart>().Select(p => p.Text)), false, from, syntax.Span));
        }
    }

    private static string? ConstantText(object? value) => value switch
    {
        string text => text,
        Computed<string> { IsConstant: true } computed => computed.Evaluate(null!),
        _ => null,
    };

    /// <summary>A property name as it's written in Meeplang: <c>MaxSize</c> becomes <c>max-size</c>.</summary>
    public static string Kebab(string name)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
                builder.Append('-');
            builder.Append(char.ToLowerInvariant(name[i]));
        }
        return builder.ToString();
    }

    private static string Normalize(string name) =>
        name.Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();

    private void Assign(object instance, PropertyInfo property, ExpressionSyntax syntax, BoundParameters result)
    {
        try
        {
            var whenGiven = property.IsDefined(typeof(WhenGivenAttribute));
            var value = Convert(whenGiven ? IfAny(syntax) : syntax, property.PropertyType, Kebab(property.Name), result);
            if (value is ICheckedComputed computed)
            {
                computed.WhenGiven = whenGiven;
                // Parameters for errors, and the rest when there are some, are only worked out for their own kind.
                computed.ForErrors = property.IsDefined(typeof(ForErrorsAttribute))
                    ? true
                    : instance.GetType().GetProperties().Any(p => p.IsDefined(typeof(ForErrorsAttribute))) ? false : null;
                computed.IsFilter = property.IsDefined(typeof(FilterConditionAttribute));
            }
            property.SetValue(instance, value);
        }
        catch (BindException exception)
        {
            Error(result, exception.Message, exception.Span);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is ArgumentException or FormatException or InvalidOperationException)
        {
            Error(result, $"{Kebab(property.Name)}: {Clean(exception.InnerException.Message)}", syntax.Span);
        }
    }

    // An expression whose members, one after another, are each read as if with ?., so one that isn't there gives null.
    private static ExpressionSyntax IfAny(ExpressionSyntax syntax) => syntax switch
    {
        MemberSyntax { Target: NameSyntax { Name: "fam" } } => syntax,
        MemberSyntax member => member with { Target = IfAny(member.Target), NullConditional = true },
        IndexSyntax index => index with { Target = IfAny(index.Target) },
        _ => syntax,
    };

    private object? Convert(ExpressionSyntax syntax, Type target, string name, BoundParameters result)
    {
        var type = Nullable.GetUnderlyingType(target) ?? target;

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Computed<>))
        {
            var valueType = type.GetGenericArguments()[0];
            if (!ExpressionCompiler.UsesMessage(syntax))
            {
                // The same for every message: work it out once.
                var value = ConvertConstant(ExpressionCompiler.Evaluate(syntax, scope), valueType, syntax.Span);
                return type.GetMethod(nameof(Computed<object>.Constant))!.Invoke(null, [value]);
            }
            var computed = Activator.CreateInstance(
                typeof(CompiledComputed<>).MakeGenericType(valueType),
                syntax,
                scope,
                pipeline.TextOf(syntax.Span))!;
            result.Computed.Add((ICheckedComputed)computed);
            return computed;
        }

        if (type == typeof(ModuleReference))
        {
            if (syntax is not NameSyntax module)
                throw new BindException($"Expected the name of a module for {name}.", syntax.Span);
            result.References.Add((module.Name, module.Span));
            return new ModuleReference(module.Name);
        }

        if (type == typeof(OriginReference))
        {
            // fam.Chat, or Chat alone: the module whose messages' descendants are gathered back (gather.md).
            var module = syntax switch
            {
                MemberSyntax { Target: NameSyntax { Name: "fam" } } member => (Name: member.Member, Span: member.MemberSpan),
                NameSyntax { Name: not ("msg" or "fam") } bare when !scope.Constants.ContainsKey(bare.Name) => (bare.Name, bare.Span),
                _ => throw new BindException($"{name} takes fam and the name of a module, as in Batch by fam.Chat or Changed by msg.Key per fam.Tick.", syntax.Span),
            };
            if (!scope.ModuleNames.Contains(module.Name))
                throw new BindException($"There's no module called {module.Name} for {name}." + Suggestions.For(module.Name, scope.ModuleNames), module.Span);
            return OriginReference.Named(module.Name);
        }

        if (type == typeof(ModuleOrCondition))
        {
            // A bare name that isn't msg, fam or a constant is a module's; anything else is a condition.
            if (syntax is NameSyntax { Name: not ("msg" or "fam") } named && !scope.Constants.ContainsKey(named.Name))
            {
                if (!scope.ModuleNames.Contains(named.Name))
                    throw new BindException($"There's no module called {named.Name} for {name}." + Suggestions.For(named.Name, scope.ModuleNames), named.Span);
                return ModuleOrCondition.Named(named.Name);
            }
            return ModuleOrCondition.When((Computed<bool>)Convert(syntax, typeof(Computed<bool>), name, result)!);
        }

        if (type == typeof(Book))
            return _book = FindBook(syntax, name);

        if (type == typeof(ItemCondition))
            return ItemCondition(syntax, name);

        if (type == typeof(TextWithValues))
            return TextWithValuesOf(syntax, name, result);

        if (type == typeof(Template))
            return scripts.ResolveTemplate(syntax, text => (Computed<string>)Convert(text, typeof(Computed<string>), name, result)!, _label, _scriptSettings, scope.Exposed);

        if (type == typeof(Meep2.SDK.Machines.MachineChoice))
        {
            var machines = scripts.Machines ?? throw new BindException($"{name} needs a machine, and this pipeline's machines haven't been read.", syntax.Span);
            return machines.Choose(syntax, scope, pipeline.TextOf(syntax.Span), result.Scripts);
        }

        if (type == typeof(EmbeddedScript))
        {
            var use = scripts.Resolve(syntax, name, _label, _scriptSettings);
            result.Scripts.Add(use);
            return use.Script;
        }

        if (type == typeof(Sensitivity))
            return LevelNames.Read(pipeline.TextOf(syntax.Span), out var notALevel) ?? throw new BindException(notALevel, syntax.Span);

        if (type.IsEnum)
        {
            // true and false are values of their own, but some choices have them beside others, as Watch's existing= does.
            var choice = syntax switch
            {
                NameSyntax word => word.Name,
                LiteralSyntax { Value: bool on } => on ? "true" : "false",
                _ => null,
            };
            if (choice is not null && Choices.TryRead(type, choice, out var parsed))
                return parsed;
            throw new BindException($"{name} needs one of: {string.Join(", ", Choices.Names(type))}.", syntax.Span);
        }

        // A range such as 1..10, for a parameter type that reads text, as Interval's range= does.
        if (syntax is BinarySyntax { Operator: ".." } range && !IsStandard(type) && FindParse(type) is { } rangeParse)
        {
            if (ExpressionCompiler.UsesMessage(syntax))
                throw new BindException($"{name} has to be the same for every message, so it can't use msg or fam.", syntax.Span);
            var bounds = $"{RangeBound(ExpressionCompiler.Evaluate(range.Left, scope).Value)}..{RangeBound(ExpressionCompiler.Evaluate(range.Right, scope).Value)}";
            try
            {
                return rangeParse.Invoke(null, [bounds, CultureInfo.InvariantCulture]);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is FormatException or ArgumentException)
            {
                throw new BindException(exception.InnerException.Message, syntax.Span);
            }
        }

        // A type of its own that reads itself from text takes a bare word as that text, as Replay's speed=max does.
        if (syntax is NameSyntax { Name: not ("msg" or "fam") } bareWord && !scope.Constants.ContainsKey(bareWord.Name)
            && !IsStandard(type) && FindParse(type) is not null)
        {
            return ConvertConstant(new ConstantValue(bareWord.Name, typeof(string)), type, syntax.Span);
        }

        if (ExpressionCompiler.UsesMessage(syntax))
            throw new BindException($"{name} has to be the same for every message, so it can't use msg or fam.", syntax.Span);
        return ConvertConstant(ExpressionCompiler.Evaluate(syntax, scope), type, syntax.Span, pipeline.TextOf(syntax.Span));
    }

    // A book from the library, named by text that's the same for every message.
    private Book FindBook(ExpressionSyntax syntax, string name)
    {
        if (ExpressionCompiler.UsesMessage(syntax) || ExpressionCompiler.Evaluate(syntax, scope).Value is not string title)
            throw new BindException($"{name} needs the name of a book from the library, such as \"Countries\".", syntax.Span);
        if (registry.BookSharedBy(title) is { } plugins)
        {
            throw new BindException(
                $"The plugins {string.Join(" and ", plugins)} both have a book called {title}, so name it with its plugin's name, as in \"{plugins[0]}.{title}\".",
                syntax.Span);
        }
        if (!registry.TryGetBook(title, out var book))
            throw new BindException($"There's no book called {title} in the library." + Suggestions.For(title, registry.Books), syntax.Span);
        if (book.Count == 0)
            throw new BindException($"The book {book.Name} is empty." + string.Concat(book.Problems.Select(p => " " + p)), syntax.Span);
        foreach (var problem in book.Problems)
            diagnostics.Warning($"{book.Name}: {problem}", syntax.Span);
        return book;
    }

    // A condition on each item of the module's book, which it calls item (library-expansion.md, Q717).
    private ItemCondition ItemCondition(ExpressionSyntax syntax, string name)
    {
        if (_book is not { } book)
            throw new BindException($"{name} needs a book named before it.", syntax.Span);
        var test = ExpressionCompiler.Compile<bool>(syntax, scope.ForItems(), book.ItemType);
        return new ItemCondition(pipeline.TextOf(syntax.Span), item => test(item));
    }

    private static object? ConvertConstant(ConstantValue constant, Type target, SourceSpan span, string? written = null)
    {
        var value = constant.Value;
        if (value is null)
        {
            return !target.IsValueType || Nullable.GetUnderlyingType(target) is not null
                ? null
                : throw new BindException($"Expected {Describe(target)}, not null.", span);
        }
        if (target.IsInstanceOfType(value))
            return value;
        if (Dynamic.TryConvert(value, target, out var converted))
            return converted;

        // Types of their own that take a duration, told how it was written, as Interval's schedule is (Q734).
        if (value is TimeSpan duration && FindFromDuration(target) is { } fromDuration)
        {
            try
            {
                return fromDuration.Invoke(null, [duration, written ?? Meep2.Shared.DurationText.Write(duration)]);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is FormatException or ArgumentException)
            {
                throw new BindException(Clean(exception.InnerException.Message), span);
            }
        }

        // Types of their own that read themselves from text, such as JsonPath, and from numbers, as ReplaySpeed does.
        if (Numbers.IsNumber(value) && !IsStandard(target) && FindParse(target) is not null)
            value = System.Convert.ToString(value, CultureInfo.InvariantCulture)!;
        if (value is string text && !IsStandard(target) && FindParse(target) is { } parse)
        {
            try
            {
                return parse.Invoke(null, [text, CultureInfo.InvariantCulture]);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is FormatException or ArgumentException)
            {
                throw new BindException(exception.InnerException.Message, Within(span, written, text, exception.InnerException));
            }
        }
        if (Numbers.IsNumber(value) && Numbers.IsNumericType(target))
            throw new BindException(Numbers.WhyNot(value, target), span);
        throw new BindException($"Expected {Describe(target)}, but this is {Dynamic.Describe(value)}.", span);
    }

    private static bool IsStandard(Type type) =>
        type.IsPrimitive || type == typeof(decimal) || type == typeof(string) || type == typeof(TimeSpan) || type == typeof(DateTime);

    private static MethodInfo? FindFromDuration(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadsDuration<>))
            ? type.GetMethod("FromDuration", BindingFlags.Public | BindingFlags.Static, [typeof(TimeSpan), typeof(string)])
            : null;

    // Where in a quoted value the text it reads went wrong, when it says (TextFormatException) and the value is written
    // as plain text in quotes on one line, so the word is underlined rather than the whole value (Q745).
    private static SourceSpan Within(SourceSpan span, string? written, string text, Exception exception)
    {
        if (exception is not TextFormatException { Length: >= 0 } at || written != "\"" + text + "\"" || text.Contains('\n', StringComparison.Ordinal))
            return span;
        var start = Math.Clamp(at.Start, 0, text.Length);
        var length = Math.Clamp(at.Length, 1, Math.Max(1, text.Length - start + 1));
        return new SourceSpan(span.Line, span.Column + 1 + start, length, span.File);
    }

    private static MethodInfo? FindParse(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IParsable<>))
            ? type.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(IFormatProvider)])
            : null;

    private static string RangeBound(object? value) => value switch
    {
        null => "",
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static string Describe(Type type)
    {
        if (type == typeof(string))
            return "text";
        if (type == typeof(TimeSpan))
            return "a duration, such as 5s or 250ms";
        if (type == typeof(bool))
            return "true or false";
        if (Numbers.IsNumericType(type))
            return Numbers.IsWholeNumberType(type) ? "a whole number" : "a number";
        return $"a {ExpressionBinder.FriendlyName(type)}";
    }

    // ArgumentException adds " (Parameter 'name')" to its message, which means nothing to someone writing Meeplang.
    private static string Clean(string message)
    {
        var index = message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return index < 0 ? message : message[..index];
    }

    private void Error(BoundParameters result, string message, SourceSpan span)
    {
        diagnostics.Error(message, span);
        result.Failed = true;
    }
}
