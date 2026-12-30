using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Meep2.Meeplang.Syntax;
using Meep2.SDK.Messages;
using Meep2.SDK.Numbers;
using Meep2.SDK.Scheduling;

namespace Meep2.Meeplang.Compilation;

internal sealed class ExpressionBinder(CompileScope scope, Type? messageType, ParameterExpression message, bool bigNumbers = false)
{
    private static readonly MethodInfo s_placeInWeek = typeof(Week).GetMethod(nameof(Week.PlaceOf))!;
    private static readonly MethodInfo s_objectEquals = typeof(object).GetMethod(nameof(Equals), BindingFlags.Public | BindingFlags.Static, [typeof(object), typeof(object)])!;

    public Expression Bind(ExpressionSyntax syntax) => syntax switch
    {
        LiteralSyntax literal => Expression.Constant(literal.Value, literal.Value?.GetType() ?? typeof(object)),
        TemplateSyntax template => Template(template),
        NameSyntax name => Name(name),
        MemberSyntax or CallSyntax or IndexSyntax => Postfix(syntax, IsExposed(syntax), static value => value),
        UnarySyntax unary => Unary(unary),
        BinarySyntax binary => Binary(binary),
        IsSyntax test => Is(test),
        ScriptSyntax script => throw new BindException($"Only a verb that runs scripts takes a {script.Language} script, and this one doesn't.", script.Span),
        _ => throw new BindException($"Meeplang can't compile {syntax.GetType().Name} yet.", syntax.Span),
    };

    /// <summary>Converts a compiled value to the type a parameter needs.</summary>
    public Expression ConvertTo(Expression value, Type type, SourceSpan span)
    {
        if (value.Type == type)
            return value;
        if (type == typeof(object))
            return Box(value);
        if (type == typeof(string))
            return Format(value, format: null);
        if (type == typeof(bool))
            return ToBool(value, span);
        if (value.Type == typeof(object))
            return DynamicConvert(value, type);
        if (value is ConstantExpression { Value: { } constant } && Numbers.IsNumber(constant) && Numbers.IsNumericType(type))
        {
            // A number written in the file is checked now, so a mistake is reported when the pipeline loads.
            return Dynamic.TryConvert(constant, type, out var fitted)
                ? Expression.Constant(fitted, type)
                : throw new BindException(Numbers.WhyNot(constant, type), span);
        }
        if (TryConvertImplicitly(value, type, out var converted))
            return converted;
        throw new BindException($"Expected {Describe(type)}, but this is {Describe(value.Type)}.", span);
    }

    /// <summary>A type's name as people would say it in an error message.</summary>
    public static string FriendlyName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }

    internal static string Describe(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (Numbers.IsWholeNumberType(type))
            return "a whole number";
        if (Numbers.IsNumericType(type))
            return "a number";
        if (type == typeof(string))
            return "text";
        if (type == typeof(bool))
            return "true or false";
        if (type == typeof(TimeSpan))
            return "a duration";
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
            return "a date and time";
        return $"a {FriendlyName(type)}";
    }

    private Expression Template(TemplateSyntax template) => Expression.Call(Dynamic.ConcatMethod, TemplateParts(template));

    /// <summary>A template's parts, each as text, in an array.</summary>
    public Expression TemplateParts(TemplateSyntax template)
    {
        var parts = template.Parts.Select(part => part switch
        {
            TextPart text => (Expression)Expression.Constant(text.Text),
            HolePart hole => Format(Bind(hole.Expression), hole.Format),
            _ => throw new BindException("Unknown part of a template.", template.Span),
        });
        return Expression.NewArrayInit(typeof(string), parts);
    }

    private Expression Name(NameSyntax name)
    {
        if (name.Name == scope.MessageName)
        {
            if (messageType is null)
                throw new BindException("msg is only there when a message arrives, so it can't be used here.", name.Span);
            return messageType == typeof(Message) ? message : Expression.Convert(message, messageType);
        }
        switch (name.Name)
        {
            case "msg" or "fam" when scope.MessageName == "item":
                throw new BindException($"This is worked out for each item of the book when the pipeline loads, so it reads item, not {name.Name}.", name.Span);
            case "fam":
                throw new BindException("fam needs a module name after it, as in fam.Schedule.", name.Span);
            case "library":
                throw new BindException("library needs a book's name after it, as in library[\"Countries\"].", name.Span);
        }
        if (scope.Constants.TryGetValue(name.Name, out var constant))
            return Expression.Constant(constant.Value, constant.Type);
        if (scope.Choices.TryGet(name.Name, out var choices))
            throw new BindException($"{name.Name} is a set of choices, so say which one, as in {name.Name}.{Choices.Names(choices)[0]}.", name.Span);
        if (scope.Choices.With(name.Name) is [var set, ..])
            throw new BindException($"There's no constant called {name.Name}. For {FriendlyName(set)}'s choice, write {FriendlyName(set)}.{name.Name}.", name.Span);
        throw new BindException(UnknownConstant(name.Name), name.Span);
    }

    private string UnknownConstant(string name) =>
        $"There's no constant called {name}." + Suggestions.For(name, scope.Constants.Keys.Append("msg").Append("fam").Concat(scope.Choices.Names));

    // Stage.review, or Stage["in review"]: one of a set the pipeline declares (Q927).
    private static ConstantExpression ChoiceOf(Type choices, string name, SourceSpan span, DayOfWeek weekStart) =>
        Choices.TryRead(choices, name, out var choice)
            ? Expression.Constant(choice, choices)
            : throw new BindException(Choices.WhyNot(choices, name, weekStart), span);

    // Stage["in review"] is checked now; Stage[msg.stage] is text read as a choice when the message arrives, so two
    // such texts can be put in order.
    private Expression ChoiceNamedBy(Type choices, ExpressionSyntax index)
    {
        if (!ExpressionCompiler.UsesMessage(index) && ExpressionCompiler.Evaluate(index, scope).Value is string name)
            return ChoiceOf(choices, name, index.Span, scope.WeekStart);
        return Expression.Convert(
            Expression.Call(Dynamic.ReadChoiceMethod, Box(Bind(index)), Expression.Constant(choices, typeof(Type))),
            typeof(Nullable<>).MakeGenericType(choices));
    }

    // A chain of members, calls and indexes, bound from the inside out, each step handing its value to the rest of the
    // chain (then). After a ?., the rest of the chain is only worked out when the value before it isn't null, as in C#:
    // in msg.Exception?.Message.Length, a message without an exception makes the whole chain null, not an error.
    // Whether the line exposes what the whole chain reads with fam (exposed) decides whether its ancestor may be read.
    private Expression Postfix(ExpressionSyntax syntax, bool exposed, Func<Expression, Expression> next)
    {
        // Any step can reach another message, such as msg.Parent.
        Func<Expression, Expression> then = value => next(Reached(value, exposed));
        switch (syntax)
        {
            case MemberSyntax { Target: NameSyntax { Name: "fam" } } fam:
                // fam?.Name is null when no message from Name comes before this one; fam.Name fails.
                return fam.NullConditional ? IfNotNull(Fam(fam, exposed), next) : next(Fam(fam, exposed));
            case MemberSyntax { NullConditional: false, Target: NameSyntax set } one when scope.Choices.TryGet(set.Name, out var choices):
                return then(ChoiceOf(choices, one.Member, one.MemberSpan, scope.WeekStart));
            case IndexSyntax { Target: NameSyntax set } one when scope.Choices.TryGet(set.Name, out var choices):
                return then(ChoiceNamedBy(choices, one.Index));
            case MemberSyntax { NullConditional: true } member:
                return Postfix(member.Target, exposed, target => ConditionalMemberOf(target, member.Member, member.MemberSpan, then));
            case MemberSyntax member:
                return Postfix(member.Target, exposed, target => then(MemberOf(target, member.Member, member.MemberSpan)));
            case CallSyntax { Callee: MemberSyntax method } call when method.Target is not NameSyntax { Name: "fam" }:
                // target?.Method(…) is null when the target is, and its arguments aren't worked out then.
                return Postfix(method.Target, exposed, target =>
                {
                    var arguments = call.Arguments.Select(Bind).ToArray();
                    return method.NullConditional
                        ? IfNotNull(target, value => then(CallOn(value, method, arguments)))
                        : then(CallOn(target, method, arguments));
                });
            case CallSyntax call:
                throw NotCallable(call);
            case IndexSyntax { Target: NameSyntax { Name: "library" } } book:
                return then(LibraryBook(book));
            case IndexSyntax index:
                return Postfix(index.Target, exposed, target => then(IndexOf(target, index)));
            default:
                return next(Bind(syntax));
        }
    }

    // A value that is, or may turn out to be, a message is refused if it's more sensitive than the one it's reached from.
    private Expression Reached(Expression value, bool exposed) =>
        messageType is not null && (typeof(Message).IsAssignableFrom(value.Type) || value.Type == typeof(object) || value.Type.IsInterface)
            ? Expression.Call(Dynamic.ReachedMethod.MakeGenericMethod(value.Type), message, value, Exposing(exposed))
            : value;

    private ConstantExpression Exposing(bool exposed) => Expression.Constant(exposed ? scope.Exposed : null, typeof(Exposures));

    // Whether a chain starts with something the line exposes, as fam.Transcript.project does when @expose names it, and
    // in fam.Transcript.project.Length or fam.Transcript.project.Trim() too.
    private bool IsExposed(ExpressionSyntax syntax)
    {
        if (scope.Exposed.IsNone)
            return false;
        var members = new Stack<string>();
        while (true)
        {
            switch (syntax)
            {
                case MemberSyntax { Target: NameSyntax { Name: "fam" } } fam:
                    return scope.Exposed.Covers(fam.Member, members);
                case MemberSyntax member:
                    members.Push(member.Member);
                    syntax = member.Target;
                    break;
                case CallSyntax { Callee: MemberSyntax method }:
                    members.Clear(); // what's called, and what's read of its answer, come after the member exposed
                    syntax = method.Target;
                    break;
                case IndexSyntax index:
                    members.Clear();
                    syntax = index.Target;
                    break;
                default:
                    return false;
            }
        }
    }

    private Expression Fam(MemberSyntax member, bool exposed)
    {
        var fam = (NameSyntax)member.Target;
        if (messageType is null)
            throw new BindException("fam is only there when a message arrives, so it can't be used here.", fam.Span);
        var target = scope.Fam(member.Member)
            ?? throw new BindException($"There's no module called {member.Member} for fam to find." + Suggestions.For(member.Member, scope.ModuleNames), member.MemberSpan);
        var found = Expression.Call(member.NullConditional ? Dynamic.FamIfAnyMethod : Dynamic.FamMethod, message, Expression.Constant(member.Member),
            Exposing(exposed));
        return target.Type is { } type ? Expression.Convert(found, type) : Expression.Convert(found, typeof(object));
    }

    private static Expression MemberOf(Expression target, string name, SourceSpan span)
    {
        var type = target.Type;
        if (type == typeof(object))
            return Expression.Call(Dynamic.GetMemberMethod, target, Expression.Constant(name));
        if (TypedMember(target, name) is { } typed)
            return DynamicFirst(type) ? Expression.Call(Dynamic.GetMemberOrMethod, Box(target), Expression.Constant(name), Box(typed)) : typed;
        if (HasDynamicMembers(type))
            return Expression.Call(Dynamic.GetMemberMethod, Box(target), Expression.Constant(name));
        throw new BindException($"{FriendlyName(type)} has no '{name}'." + Suggestions.For(name, MemberNames(type)), span);
    }

    // target?.name, then the rest of the chain: null when the target is null, or when a member only known on arrival
    // isn't there (or is null). A member a typed value can't have is still an error, so a typo is caught at load (Q360).
    private static Expression ConditionalMemberOf(Expression target, string name, SourceSpan span, Func<Expression, Expression> then)
    {
        var type = target.Type;
        if (type == typeof(object))
            return IfNotNull(Expression.Call(Dynamic.GetMemberIfAnyMethod, target, Expression.Constant(name)), then);
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (DynamicFirst(underlying) && FindProperty(underlying, name) is not null)
            return IfNotNull(target, value => then(Expression.Call(Dynamic.GetMemberOrMethod, Box(value), Expression.Constant(name), Box(TypedMember(value, name)!))));
        if (FindProperty(underlying, name) is not null || underlying.GetField(name, BindingFlags.Public | BindingFlags.Instance) is not null)
            return IfNotNull(target, value => then(TypedMember(value, name)!));
        if (HasDynamicMembers(type))
            return IfNotNull(Expression.Call(Dynamic.GetMemberIfAnyMethod, Box(target), Expression.Constant(name)), then);
        throw new BindException($"{FriendlyName(underlying)} has no '{name}'." + Suggestions.For(name, MemberNames(underlying)), span);
    }

    private static Expression? TypedMember(Expression target, string name)
    {
        if (FindProperty(target.Type, name) is { } property)
            return Expression.Property(target, property);
        if (target.Type.GetField(name, BindingFlags.Public | BindingFlags.Instance) is { } field)
            return Expression.Field(target, field);
        return null;
    }

    private static bool HasDynamicMembers(Type type) => typeof(IHasDynamicMembers).IsAssignableFrom(type) || type == typeof(JsonElement);

    // A message whose members by name win over its typed members of the same name (sql.md, Q768).
    private static bool DynamicFirst(Type type) => HasDynamicMembers(type) && type.IsDefined(typeof(DynamicMembersFirstAttribute), inherit: false);

    // Works out the target once and gives null if it's null, without working out what follows; otherwise what access
    // makes of it (its value, for a nullable value type). A value type that can't be null is just accessed.
    private static Expression IfNotNull(Expression target, Func<Expression, Expression> access)
    {
        var type = target.Type;
        var underlying = Nullable.GetUnderlyingType(type);
        if (type.IsValueType && underlying is null)
            return access(target);
        var held = Expression.Variable(type, "target");
        var isNull = underlying is not null
            ? (Expression)Expression.Not(Expression.Property(held, nameof(Nullable<int>.HasValue)))
            : Expression.ReferenceEqual(held, Expression.Constant(null, type));
        var value = access(underlying is not null ? Expression.Property(held, nameof(Nullable<int>.Value)) : held);
        var resultType = value.Type.IsValueType && Nullable.GetUnderlyingType(value.Type) is null
            ? typeof(Nullable<>).MakeGenericType(value.Type)
            : value.Type;
        return Expression.Block(
            resultType,
            [held],
            Expression.Assign(held, target),
            Expression.Condition(
                isNull,
                Expression.Constant(null, resultType),
                value.Type == resultType ? value : Expression.Convert(value, resultType)));
    }

    private static Expression CallOn(Expression target, MemberSyntax method, Expression[] arguments)
    {
        if (target.Type == typeof(object) || target.Type == typeof(JsonElement))
        {
            return Expression.Call(
                Dynamic.InvokeMethod,
                Box(target),
                Expression.Constant(method.Member),
                Expression.NewArrayInit(typeof(object), arguments.Select(Box)));
        }
        return TypedCall(target, method.Member, arguments, method.MemberSpan);
    }

    // library["Book"]: a book from the library, found when the pipeline loads, so the rest of the chain is checked
    // against its item type (library-expansion.md, Q732).
    private Expression LibraryBook(IndexSyntax index)
    {
        if (scope.Library is not { } library)
            throw new BindException("library isn't there here: it's for a pipeline's parameters.", index.Target.Span);
        if (ExpressionCompiler.UsesMessage(index.Index))
            throw new BindException("A book's name has to be the same for every message, so it can't use msg or fam.", index.Index.Span);
        if (ExpressionCompiler.Evaluate(index.Index, scope).Value is not string name)
            throw new BindException("library needs a book's name as text, as in library[\"Countries\"].", index.Index.Span);
        var found = library(name) ?? throw new BindException($"There's no book called {name} in the library." + Suggestions.For(name, scope.BookNames), index.Index.Span);
        return Expression.Constant(found, found.GetType());
    }

    private static BindException NotCallable(CallSyntax call) => call.Callee switch
    {
        NameSyntax { Name: "secret" } secret => new BindException("secret() isn't supported yet. It arrives with the secret store.", secret.Span),
        NameSyntax function => new BindException($"There's no function called {function.Name}.", function.Span),
        _ => new BindException("Only methods can be called, as in msg.Error.Contains(\"timeout\").", call.Span),
    };

    private static Expression TypedCall(Expression target, string name, Expression[] arguments, SourceSpan span)
    {
        var candidates = AllMethods(target.Type)
            .Where(m => m.Name == name && !m.IsGenericMethodDefinition && m.GetParameters().Length == arguments.Length)
            .ToList();

        // Prefer a method whose parameters match exactly, then one the values can be converted to.
        foreach (var exactOnly in new[] { true, false })
        {
            foreach (var candidate in candidates)
            {
                var parameters = candidate.GetParameters();
                var converted = new Expression[arguments.Length];
                var fits = true;
                for (var i = 0; i < arguments.Length && fits; i++)
                {
                    if (exactOnly)
                    {
                        fits = arguments[i].Type == parameters[i].ParameterType;
                        converted[i] = arguments[i];
                    }
                    else
                    {
                        fits = TryConvertImplicitly(arguments[i], parameters[i].ParameterType, out converted[i]);
                    }
                }
                if (fits)
                    return Expression.Call(target, candidate, converted);
            }
        }

        var names = AllMethods(target.Type).Select(m => m.Name);
        throw new BindException(
            candidates.Count == 0
                ? $"{FriendlyName(target.Type)} has no method {name} that takes {arguments.Length} value(s)." + Suggestions.For(name, names)
                : $"{FriendlyName(target.Type)}.{name} can't take these values.",
            span);
    }

    private Expression IndexOf(Expression target, IndexSyntax index)
    {
        var position = Bind(index.Index);
        var type = target.Type;
        if (type.IsArray)
            return Expression.ArrayIndex(target, ConvertTo(position, typeof(int), index.Index.Span));
        if (type != typeof(object) && type != typeof(JsonElement) && !typeof(IHasDynamicMembers).IsAssignableFrom(type))
        {
            foreach (var indexer in AllProperties(type).Where(p => p.GetIndexParameters().Length == 1))
            {
                if (TryConvertImplicitly(position, indexer.GetIndexParameters()[0].ParameterType, out var converted))
                    return Expression.MakeIndex(target, indexer, [converted]);
            }
        }
        return Expression.Call(Dynamic.IndexMethod, Box(target), Box(position));
    }

    private Expression Unary(UnarySyntax unary)
    {
        var operand = Bind(unary.Operand);
        if (unary.Operator == "not")
            return Expression.Not(ToBool(operand, unary.Operand.Span));
        if (operand.Type == typeof(object) || IsNullableValue(operand.Type))
            return Expression.Call(Dynamic.NegateMethod, Box(operand));
        switch (Numbers.KindOf(operand.Type))
        {
            case NumberKind.Exact:
                return Expression.Negate(ToDecimal(operand));
            case NumberKind.Approximate:
                return Expression.Negate(ToDouble(operand));
            case NumberKind.Big:
                return Expression.Call(Numbers.NegateMethod, Box(operand));
        }
        try
        {
            return Expression.Negate(operand);
        }
        catch (InvalidOperationException)
        {
            throw new BindException($"Can't make {Describe(operand.Type)} negative.", unary.Span);
        }
    }

    private Expression Binary(BinarySyntax binary)
    {
        if (binary.Operator == "..")
            throw new BindException("A range such as 1..10 is only used for a parameter that takes one, as range=1..10.", binary.Span);

        // When the left's type tests settle an and or an or for this message type, the right is never worked out, so
        // it needn't fit: msg is Number or msg.Count > 1 lets every Number through, though a Number has no Count.
        if (binary.Operator is "and" or "or" && Settled(binary.Left) is { } known && known == (binary.Operator == "or"))
        {
            // The right is still checked against the type the left narrows it to, if it does, so a mistake in it is
            // reported whatever types arrive.
            if (Narrowed(binary) is var narrowed && narrowed != this)
                narrowed.Bind(binary.Right);
            return Expression.Constant(known);
        }

        if (binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
            return Comparison(binary);

        var left = Bind(binary.Left);
        var right = binary.Operator switch
        {
            "and" or "or" => Narrowed(binary).Bind(binary.Right),
            // Text in quotes stays text, as something to show: msg?.Event ?? 'nothing yet'.
            "??" when IsBareWord(binary.Right) => ChoiceBeside(binary.Right, left),
            _ => Bind(binary.Right),
        };
        return binary.Operator switch
        {
            "and" => Expression.AndAlso(ToBool(left, binary.Left.Span), ToBool(right, binary.Right.Span)),
            "or" => Expression.OrElse(ToBool(left, binary.Left.Span), ToBool(right, binary.Right.Span)),
            "+" or "-" or "*" or "/" or "%" => Arithmetic(binary.Operator, left, right, binary.Span),
            "??" => Coalesce(left, right),
            _ => throw new BindException($"Meeplang can't compile {binary.Operator} yet.", binary.Span),
        };
    }

    // A side that's only a name or text may be one of an enumeration's choices, and only the other side can say so
    // (Q920): msg.Event == deleted, or 'Deleted' == msg.Event.
    private Expression Comparison(BinarySyntax binary)
    {
        if (WordIn(binary.Left) is not null)
        {
            var right = Bind(binary.Right);
            CheckOrder(binary.Operator, binary.Left, right);
            return Comparison(binary.Operator, ChoiceBeside(binary.Left, right), right, binary.Span);
        }
        var left = Bind(binary.Left);
        CheckOrder(binary.Operator, binary.Right, left);
        return Comparison(binary.Operator, left, ChoiceBeside(binary.Right, left), binary.Span);
    }

    // msg.stage >= 'in review' would go by the alphabet, which nobody who declares an order for that text wants (Q931).
    private void CheckOrder(string op, ExpressionSyntax syntax, Expression value)
    {
        if (op is "==" or "!=" || value.Type != typeof(object) && value.Type != typeof(string))
            return;
        if (syntax is LiteralSyntax { Value: string text } && scope.Choices.With(text) is [var set, ..])
            throw new BindException($"In quotes, {text} is text, so this would go by the alphabet. To go by {FriendlyName(set)}'s order, write {FriendlyName(set)}['{text}'].", syntax.Span);
    }

    // What's written beside a value: one of the choices, if the value is an enumeration's, and otherwise what it is
    // anywhere else. A name that isn't a choice is a mistake found now, rather than a comparison that's never true.
    private Expression ChoiceBeside(ExpressionSyntax syntax, Expression value)
    {
        if (Choices.Of(value.Type) is { } choices && WordIn(syntax) is { } word)
            return ChoiceOf(choices, word, syntax.Span, scope.WeekStart);
        if (syntax is NameSyntax name && IsBareWord(name) && (value.Type == typeof(object) || value.Type == typeof(string)))
            return DeclaredChoice(name);
        return Bind(syntax);
    }

    // A bare name beside text, or a value that's only known when a message arrives: a choice the pipeline declares, if
    // one set of them has it (Q930).
    private ConstantExpression DeclaredChoice(NameSyntax name) => scope.Choices.With(name.Name) switch
    {
        [var set] => ChoiceOf(set, name.Name, name.Span, scope.WeekStart),
        [] => throw new BindException($"{UnknownConstant(name.Name)} If it's text, put it in quotes.", name.Span),
        [var one, var other, ..] => throw new BindException(
            $"{name.Name} could be {FriendlyName(one)}'s or {FriendlyName(other)}'s, so say which: {FriendlyName(one)}.{name.Name} or {FriendlyName(other)}.{name.Name}.", name.Span),
    };

    // The word or text an expression is, if it's no more than that: a bare word, text in quotes, or a constant that's text.
    private string? WordIn(ExpressionSyntax syntax) => syntax switch
    {
        LiteralSyntax { Value: string text } => text,
        NameSyntax name when scope.Constants.TryGetValue(name.Name, out var constant) => constant.Value as string,
        NameSyntax name when IsBareWord(name) => name.Name,
        _ => null,
    };

    // Whether it's a name that means nothing by itself, so it can only be one of an enumeration's choices. A constant
    // comes first, so a choice added later never changes what a pipeline means (Q922).
    private bool IsBareWord(ExpressionSyntax syntax) =>
        syntax is NameSyntax { Name: not ("msg" or "fam" or "library") } name && name.Name != scope.MessageName
        && !scope.Constants.ContainsKey(name.Name) && !scope.Choices.TryGet(name.Name, out _);

    private Expression Arithmetic(string op, Expression left, Expression right, SourceSpan span)
    {
        if (left.Type == typeof(object) || right.Type == typeof(object))
            return Expression.Call(Dynamic.ArithmeticMethod, Expression.Constant(op), Box(left), Box(right));
        if (op == "+" && (left.Type == typeof(string) || right.Type == typeof(string)))
            return Expression.Call(Dynamic.ConcatMethod, Expression.NewArrayInit(typeof(string), Format(left, null), Format(right, null)));
        // A number that may be null, as from ?., is worked out when it arrives, so null says what went wrong.
        if (IsNullableValue(left.Type) || IsNullableValue(right.Type))
            return Expression.Call(Dynamic.ArithmeticMethod, Expression.Constant(op), Box(left), Box(right));

        var leftKind = Numbers.KindOf(left.Type);
        var rightKind = Numbers.KindOf(right.Type);
        if (leftKind != NumberKind.None && rightKind != NumberKind.None)
        {
            // A double is approximate already, so a sum with one is done in double.
            if (leftKind == NumberKind.Approximate || rightKind == NumberKind.Approximate)
            {
                var a = ToDouble(left);
                var b = ToDouble(right);
                return op switch
                {
                    "+" => Expression.Add(a, b),
                    "-" => Expression.Subtract(a, b),
                    "*" => Expression.Multiply(a, b),
                    "/" => Expression.Call(Numbers.DivideApproximateMethod, a, b),
                    _ => Expression.Call(Numbers.RemainderApproximateMethod, a, b),
                };
            }

            // Big numbers, or a sum that has already gone beyond decimal for this message type.
            if (bigNumbers || leftKind == NumberKind.Big || rightKind == NumberKind.Big)
                return Expression.Call(Numbers.ArithmeticMethod, Expression.Constant(op), Box(left), Box(right));

            var method = op switch
            {
                "+" => Numbers.AddMethod,
                "-" => Numbers.SubtractMethod,
                "*" => Numbers.MultiplyMethod,
                "/" => Numbers.DivideMethod,
                _ => Numbers.RemainderMethod,
            };
            return Expression.Call(method, ToDecimal(left), ToDecimal(right));
        }

        var kind = op switch
        {
            "+" => ExpressionType.Add,
            "-" => ExpressionType.Subtract,
            "*" => ExpressionType.Multiply,
            "/" => ExpressionType.Divide,
            _ => ExpressionType.Modulo,
        };
        try
        {
            return Expression.MakeBinary(kind, left, right);
        }
        catch (InvalidOperationException)
        {
            throw new BindException($"Can't use {op} with {Describe(left.Type)} and {Describe(right.Type)}.", span);
        }
    }

    // A comparison of values whose types, or whether there are any, are only known when a message arrives.
    private MethodCallExpression CompareOnArrival(string op, Expression left, Expression right) =>
        Expression.Call(Dynamic.CompareMethod, Expression.Constant(op), Box(left), Box(right), Expression.Constant(scope.WeekStart));

    // How far into the pipeline's week a day is (Q929), since .NET numbers the days from Sunday wherever weeks start.
    private MethodCallExpression PlaceInWeek(Expression day) => Expression.Call(s_placeInWeek, day, Expression.Constant(scope.WeekStart));

    private Expression Comparison(string op, Expression left, Expression right, SourceSpan span)
    {
        if (left.Type == typeof(object) || right.Type == typeof(object))
            return CompareOnArrival(op, left, right);

        var kind = op switch
        {
            "==" => ExpressionType.Equal,
            "!=" => ExpressionType.NotEqual,
            "<" => ExpressionType.LessThan,
            "<=" => ExpressionType.LessThanOrEqual,
            ">" => ExpressionType.GreaterThan,
            _ => ExpressionType.GreaterThanOrEqual,
        };
        var equality = op is "==" or "!=";

        var leftKind = Numbers.KindOf(left.Type);
        var rightKind = Numbers.KindOf(right.Type);
        // A choice with text that's only known when a message arrives, or that may be null, is compared then. Two of the
        // same enumeration are compared as the numbers behind them, in the order it declares, but for days of the week.
        var leftChoices = Choices.Of(left.Type);
        var rightChoices = Choices.Of(right.Type);
        if ((leftChoices is not null && right.Type == typeof(string)) || (rightChoices is not null && left.Type == typeof(string)))
            return CompareOnArrival(op, left, right);
        if (!equality && left.Type == typeof(DayOfWeek) && right.Type == typeof(DayOfWeek))
            return Expression.MakeBinary(kind, PlaceInWeek(left), PlaceInWeek(right));
        if (leftChoices is not null && left.Type == right.Type && left.Type.IsEnum)
        {
            var number = Enum.GetUnderlyingType(leftChoices) == typeof(ulong) ? typeof(ulong) : typeof(long);
            return Expression.MakeBinary(kind, Expression.Convert(left, number), Expression.Convert(right, number));
        }
        if (leftChoices is not null && rightChoices is not null && leftChoices != rightChoices)
            throw new BindException($"Can't compare {Describe(left.Type)} with {Describe(right.Type)}.", span);

        if ((leftKind == NumberKind.None) != (rightKind == NumberKind.None) && (left.Type == typeof(string) || right.Type == typeof(string)))
            throw new BindException($"Can't compare {Describe(left.Type)} with {Describe(right.Type)}.", span);

        // Values that may be null, and text in order, are compared when they arrive, where ordering anything against
        // null is false (Q361).
        if (IsNullableValue(left.Type) || IsNullableValue(right.Type) || (!equality && (left.Type == typeof(string) || right.Type == typeof(string))))
            return CompareOnArrival(op, left, right);

        if (leftKind != NumberKind.None && rightKind != NumberKind.None)
        {
            if (leftKind == NumberKind.Approximate || rightKind == NumberKind.Approximate)
                return Expression.MakeBinary(kind, ToDouble(left), ToDouble(right));
            if (leftKind == NumberKind.Big || rightKind == NumberKind.Big)
                return CompareOnArrival(op, left, right);
            // Whole numbers compare exactly as themselves, which saves converting them to decimal.
            if (WholeType(left) is { } leftWhole && WholeType(right) is { } rightWhole)
            {
                var common = leftWhole == typeof(long) || rightWhole == typeof(long) ? typeof(long) : typeof(int);
                return Expression.MakeBinary(kind, AsWhole(left, common), AsWhole(right, common));
            }
            return Expression.MakeBinary(kind, ToDecimal(left), ToDecimal(right));
        }
        try
        {
            return Expression.MakeBinary(kind, left, right);
        }
        catch (InvalidOperationException)
        {
            if (equality)
            {
                if (!left.Type.IsAssignableFrom(right.Type) && !right.Type.IsAssignableFrom(left.Type))
                    throw new BindException($"Can't compare {Describe(left.Type)} with {Describe(right.Type)}.", span);
                var equal = Expression.Call(s_objectEquals, Box(left), Box(right));
                return op == "==" ? equal : Expression.Not(equal);
            }
            if (typeof(IComparable).IsAssignableFrom(left.Type) && left.Type == right.Type)
                return CompareOnArrival(op, left, right);
            throw new BindException($"Can't compare {Describe(left.Type)} with {Describe(right.Type)} using {op}.", span);
        }
    }

    // a ?? b: a, or b when a is null. b is only worked out when it's needed. Where the two can't share a type without
    // a conversion that might fail, such as text and a number, the result is whichever comes, as an object.
    private static Expression Coalesce(Expression left, Expression right)
    {
        if (left.Type.IsValueType && !IsNullableValue(left.Type))
            return left; // never null
        if (left.Type != typeof(object) && right.Type != typeof(object))
        {
            // For a nullable value, a default of its own type makes a value that can't be null: int? ?? 0 is an int.
            var target = Nullable.GetUnderlyingType(left.Type);
            if (target is not null && (right.Type == target || IsWidening(right.Type, target) || right is ConstantExpression)
                && TryConvertImplicitly(right, target, out var converted))
                return Expression.Coalesce(left, converted);
            if (right.Type == left.Type || left.Type.IsAssignableFrom(right.Type))
                return Expression.Coalesce(left, right.Type == left.Type ? right : Expression.Convert(right, left.Type));
        }
        return Expression.Coalesce(Box(left), Box(right));
    }

    private static bool IsNullableValue(Type type) => Nullable.GetUnderlyingType(type) is not null;

    // The binder for the right of an and or an or. Once the left has tested msg's type, the right only runs for
    // messages of that type, so it's compiled for that type: msg is Tick and msg.Count > 2 fits any message (Q113).
    // After or, it's the type the left ruled out: msg is not Tick or msg.Count > 2.
    private ExpressionBinder Narrowed(BinarySyntax binary)
    {
        if (messageType is null || TestedType(binary.Left, whenTrue: binary.Operator == "and") is not { } tested)
            return this;
        // Keep the type already known when it's more specific, as for msg is Message.
        return tested.IsAssignableFrom(messageType) ? this : new ExpressionBinder(scope, tested, message, bigNumbers);
    }

    // The type msg must have for a condition to come out as whenTrue says, if a test of msg's type decides it.
    private Type? TestedType(ExpressionSyntax condition, bool whenTrue) => condition switch
    {
        IsSyntax { Operand: NameSyntax { Name: "msg" } } test when test.Negated != whenTrue => scope.MessageType(test.TypeName),
        // For a and b to be true, both are; for a or b to be false, both are. Either side's test then holds.
        BinarySyntax { Operator: "and" } both when whenTrue => Narrower(TestedType(both.Left, true), TestedType(both.Right, true)),
        BinarySyntax { Operator: "or" } both when !whenTrue => Narrower(TestedType(both.Left, false), TestedType(both.Right, false)),
        UnarySyntax { Operator: "not" } not => TestedType(not.Operand, !whenTrue),
        _ => null,
    };

    // Whether a condition is true or false for every message of this type, from its tests of msg's type alone, or
    // null if that can't be told. The loader narrows types the same way (Q479).
    private bool? Settled(ExpressionSyntax condition) =>
        messageType is null ? null : new TypeTests(scope.MessageType).Settled(condition, messageType);

    private static Type? Narrower(Type? a, Type? b) =>
        a is null ? b : b is null ? a : a.IsAssignableFrom(b) ? b : a;

    private Expression Is(IsSyntax test)
    {
        var type = scope.MessageType(test.TypeName)
            ?? throw new BindException(scope.NoMessageType(test.TypeName), test.Span);
        Expression result = Expression.TypeIs(Box(Bind(test.Operand)), type);
        return test.Negated ? Expression.Not(result) : result;
    }

    private static Expression ToBool(Expression value, SourceSpan span)
    {
        if (value.Type == typeof(bool))
            return value;
        if (value.Type == typeof(bool?))
            return Expression.Equal(value, Expression.Constant(true, typeof(bool?)));
        if (value.Type == typeof(object))
            return Expression.Call(Dynamic.IsTrueMethod, value);
        throw new BindException($"This is {Describe(value.Type)}, not true or false.", span);
    }

    private static Expression Format(Expression value, string? format) =>
        value.Type == typeof(string) && format is null
            ? value
            : Expression.Call(Dynamic.FormatMethod, Box(value), Expression.Constant(format, typeof(string)));

    // A constant is boxed once, when the expression is compiled, rather than each time it's worked out.
    private static Expression Box(Expression value) =>
        value.Type == typeof(object) ? value
        : value is ConstantExpression constant ? Expression.Constant(constant.Value, typeof(object))
        : Expression.Convert(value, typeof(object));

    private static Expression DynamicConvert(Expression value, Type type) =>
        Expression.Convert(Expression.Call(Dynamic.ConvertToMethod, Box(value), Expression.Constant(type, typeof(Type))), type);

    // A number as a decimal, for a typed sum. Only for decimal and the whole-number types up to 64 bits.
    private static Expression ToDecimal(Expression value)
    {
        if (value.Type == typeof(decimal))
            return value;
        var type = Nullable.GetUnderlyingType(value.Type);
        if (type is not null)
            value = Expression.Convert(value, type);
        return value.Type == typeof(decimal) ? value : Expression.Convert(value, typeof(decimal));
    }

    // A number of any kind as a double.
    private static Expression ToDouble(Expression value)
    {
        if (value.Type == typeof(double))
            return value;
        var type = Nullable.GetUnderlyingType(value.Type);
        if (type is not null)
            value = Expression.Convert(value, type);
        return value.Type == typeof(double) ? value : Expression.Convert(value, typeof(double));
    }

    // The whole-number type to compare a value as, if it's a whole number that fits in a long: int or long.
    private static Type? WholeType(Expression value)
    {
        if (value is ConstantExpression { Value: decimal constant })
        {
            if (!decimal.IsInteger(constant))
                return null;
            return constant is >= int.MinValue and <= int.MaxValue ? typeof(int)
                : constant is >= long.MinValue and <= long.MaxValue ? typeof(long)
                : null;
        }
        var type = value.Type;
        if (type == typeof(int) || type == typeof(short) || type == typeof(byte) || type == typeof(sbyte) || type == typeof(ushort))
            return typeof(int);
        return type == typeof(long) || type == typeof(uint) ? typeof(long) : null;
    }

    private static Expression AsWhole(Expression value, Type type)
    {
        if (value is ConstantExpression { Value: decimal constant })
            return type == typeof(int) ? Expression.Constant((int)constant) : Expression.Constant((long)constant);
        return value.Type == type ? value : Expression.Convert(value, type);
    }

    private static bool TryConvertImplicitly(Expression value, Type type, out Expression converted)
    {
        converted = value;
        if (value.Type == type)
            return true;
        if (type.IsAssignableFrom(value.Type))
        {
            converted = Expression.Convert(value, type);
            return true;
        }
        if (value.Type == typeof(object))
        {
            converted = DynamicConvert(value, type);
            return true;
        }
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (IsWidening(value.Type, target) || (target == value.Type && target != type))
        {
            converted = Expression.Convert(value, type);
            return true;
        }
        return TryConvertNumber(value, type, out converted);
    }

    // Numbers convert to any numeric type: a constant now, if it fits; exact numbers to doubles and decimals directly;
    // and anything to a whole-number type or a decimal when each message arrives, if it's whole and fits.
    private static bool TryConvertNumber(Expression value, Type type, out Expression converted)
    {
        converted = value;
        var target = Nullable.GetUnderlyingType(type) ?? type;
        var from = Numbers.KindOf(value.Type);
        if (from == NumberKind.None || Numbers.KindOf(target) == NumberKind.None)
            return false;

        if (value is ConstantExpression { Value: { } constant })
        {
            if (!Dynamic.TryConvert(constant, type, out var fitted))
                return false;
            converted = Expression.Constant(fitted, type);
            return true;
        }

        Expression result;
        if (Numbers.KindOf(target) == NumberKind.Approximate)
            result = target == typeof(double) ? ToDouble(value) : Expression.Convert(ToDouble(value), target);
        else if (target == typeof(decimal) && from == NumberKind.Exact)
            result = ToDecimal(value);
        else if (target == typeof(BigDecimal) && from == NumberKind.Exact)
            result = Expression.Convert(ToDecimal(value), typeof(BigDecimal));
        else
            result = DynamicConvert(value, target);
        converted = result.Type == type ? result : Expression.Convert(result, type);
        return true;
    }

    private static bool IsWidening(Type from, Type to)
    {
        static int Rank(Type t) =>
            t == typeof(byte) || t == typeof(short) || t == typeof(int) ? 1
            : t == typeof(long) ? 2
            : t == typeof(float) || t == typeof(double) ? 3
            : 0;
        var fromRank = Rank(from);
        var toRank = Rank(to);
        return fromRank > 0 && toRank > fromRank;
    }

    // Walks base types first-declared-wins, so a property a record redeclares doesn't look ambiguous.
    internal static PropertyInfo? FindProperty(Type type, string name)
    {
        foreach (var candidate in AllProperties(type))
        {
            if (candidate.Name == name && candidate.GetIndexParameters().Length == 0 && candidate.GetMethod is { IsPublic: true })
                return candidate;
        }
        return null;
    }

    private static IEnumerable<PropertyInfo> AllProperties(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                yield return property;
        }
        if (type.IsInterface)
        {
            foreach (var inherited in type.GetInterfaces())
            {
                foreach (var property in inherited.GetProperties())
                    yield return property;
            }
        }
    }

    private static IEnumerable<MethodInfo> AllMethods(Type type)
    {
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance).AsEnumerable();
        if (type.IsInterface)
            methods = methods.Concat(type.GetInterfaces().SelectMany(i => i.GetMethods()));
        return methods.Where(m => !m.IsSpecialName);
    }

    private static IEnumerable<string> MemberNames(Type type) =>
        AllProperties(type).Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name)
            .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => f.Name));
}
