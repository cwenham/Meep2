using System.Linq.Expressions;
using System.Reflection;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;

namespace Meep2.Meeplang.Loading;

/// <summary>What the loader knows about one inflection of a verb.</summary>
public sealed class ModuleRegistration
{
    internal ModuleRegistration(string verb, string inflection, Type moduleType, Type? parametersType, Func<object?, AModule> create)
    {
        Verb = verb;
        Inflection = inflection;
        ModuleType = moduleType;
        ParametersType = parametersType;
        Create = create;
        IsSource = typeof(ASource).IsAssignableFrom(moduleType);
        IsPassthrough = DerivesFrom(moduleType, typeof(APassthrough<>));
        InputType = IsSource ? null : FindInputType(moduleType);
        var emits = moduleType.GetCustomAttributes<EmitsAttribute>().ToList();
        Emits = [.. emits.Select(a => a.MessageType)];
        _emitsWhen = [.. emits.Select(a => (a.MessageType, a.When is null ? null : SwitchFor(moduleType, parametersType, a)))];
        EmitsInput = moduleType.IsDefined(typeof(EmitsInputAttribute), inherit: false);
        StateMerges = moduleType.GetCustomAttribute<StateMergesAttribute>(inherit: false)?.Merges ?? true;
        Untrusted = moduleType.IsDefined(typeof(UntrustedAttribute), inherit: false);
        FollowsInstructions = moduleType.IsDefined(typeof(FollowsInstructionsAttribute), inherit: false);
        Sensitivity = SensitivityAttribute.Of(moduleType);
        BringsFamily = moduleType.IsDefined(typeof(BringsFamilyAttribute), inherit: false);
        Lossless = moduleType.IsDefined(typeof(LosslessAttribute), inherit: false);
        WhyNot = FindWhyNot(moduleType, parametersType);
        ChosenForEachMessage = WhyNot is not null && moduleType.IsDefined(typeof(ChosenForEachMessageAttribute), inherit: false);
        MostAtOnce = FindMostAtOnce(moduleType, parametersType);
        _emitted = FindEmitted(moduleType, parametersType);
        _untrustedWith = FindUntrustedWith(moduleType, parametersType);
        _exitWith = FindExitWith(moduleType, parametersType);
        _filesWith = FindFilesWith(moduleType, parametersType);
        _undeclaredExit = Exit.Undeclared(moduleType);
        KeepsState = moduleType.IsDefined(typeof(KeepsStateAttribute), inherit: false);
        Reconfigure = FindReconfigure(moduleType, parametersType);
        var declared = moduleType.GetCustomAttribute<RoleAttribute>()?.Role;
        Role = declared ?? (IsSource ? VerbRole.Source : IsRouter ? VerbRole.Router : VerbRole.Step);
        RoleDeclared = declared is not null;
        if (RoleProblem() is { } problem)
            throw new ArgumentException(problem, nameof(moduleType));
        try
        {
            RequiredPermissions = RequiresPermissionAttribute.Of(moduleType);
            CheckedPermissions = ChecksPermissionAttribute.Of(moduleType);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException(exception.Message, nameof(moduleType), exception);
        }
    }

    /// <summary>
    /// The permissions the inflection always needs (<see cref="RequiresPermissionAttribute"/>), which a pipeline can't
    /// remove; <c>@permission</c> adds to them (Q263).
    /// </summary>
    public IReadOnlyList<PermissionName> RequiredPermissions { get; }

    /// <summary>
    /// What the inflection checks in its own code, for tools (<see cref="ChecksPermissionAttribute"/>, Q315), as
    /// "meep.files.write, on each file it writes".
    /// </summary>
    public IReadOnlyList<string> CheckedPermissions { get; } = [];

    /// <summary>
    /// What the verb does with messages: declared with <see cref="RoleAttribute"/>, or else worked out from the class.
    /// A source is a <see cref="VerbRole.Source"/>, a module that implements <see cref="IRouteMessages"/> a
    /// <see cref="VerbRole.Router"/>, and any other a <see cref="VerbRole.Step"/>.
    /// </summary>
    public VerbRole Role { get; }

    /// <summary>Whether <see cref="Role"/> was declared with <see cref="RoleAttribute"/>, rather than worked out.</summary>
    public bool RoleDeclared { get; }

    private bool IsRouter => typeof(IRouteMessages).IsAssignableFrom(ModuleType);

    // Why the declared role doesn't fit the class, or null if it does.
    private string? RoleProblem() => Role switch
    {
        VerbRole.Source or VerbRole.Inlet when !IsSource =>
            $"{ModuleType.Name} declares the role {Role}, which is for sources, but it handles messages. Give it {nameof(VerbRole.Step)}, {nameof(VerbRole.Filter)}, {nameof(VerbRole.Outlet)} or {nameof(VerbRole.Tap)}, or none.",
        not (VerbRole.Source or VerbRole.Inlet) when IsSource =>
            $"{ModuleType.Name} is a source, so it can't declare the role {Role}. A source is a {nameof(VerbRole.Source)}, or an {nameof(VerbRole.Inlet)} if its messages come from outside the pipeline.",
        VerbRole.Filter when !EmitsInput && !IsPassthrough =>
            $"{ModuleType.Name} declares the role {nameof(VerbRole.Filter)}, but a filter passes on what it receives, so it needs [EmitsInput] too.",
        VerbRole.Router when !IsRouter =>
            $"{ModuleType.Name} declares the role {nameof(VerbRole.Router)}, but only a module that implements {nameof(IRouteMessages)} routes messages to copies of a branch.",
        _ => null,
    };

    /// <summary>The verb's name.</summary>
    public string Verb { get; }

    /// <summary>How the verb is written, from <see cref="VerbAttribute.Usage"/>, if the inflection says.</summary>
    public string? Usage => ModuleType.GetCustomAttribute<VerbAttribute>(inherit: false)?.Usage;

    /// <summary>
    /// The verb's own name when <see cref="Verb"/> is another name for it (<see cref="VerbAttribute.Alias"/>), as
    /// <c>Authorise</c> for <c>Authorize</c>, or null.
    /// </summary>
    public string? AliasOf { get; init; }

    /// <summary>The plugin it comes from, by the name the pipeline gave it, or null for one that came with Meep.</summary>
    public string? Plugin { get; init; }

    /// <summary>The inflection's own name, such as <c>HTTP</c>.</summary>
    public string Inflection { get; }

    /// <summary>The class that provides it.</summary>
    public Type ModuleType { get; }

    /// <summary>The module's parameters record, or null if it takes none.</summary>
    public Type? ParametersType { get; }

    /// <summary>Whether it's a source (fountainhead).</summary>
    public bool IsSource { get; }

    /// <summary>Whether messages pass straight through it.</summary>
    public bool IsPassthrough { get; }

    /// <summary>The most general message type it handles, or null for a source.</summary>
    public Type? InputType { get; }

    /// <summary>The message types it declares it emits.</summary>
    public IReadOnlyList<Type> Emits { get; }

    /// <summary>Whether it passes on the messages it receives.</summary>
    public bool EmitsInput { get; }

    /// <summary>The inflection's name its state is kept under, if not its own (<see cref="KeepsStateAsAttribute"/>).</summary>
    public string? StateName => ModuleType.GetCustomAttribute<KeepsStateAsAttribute>(inherit: false)?.Inflection;

    /// <summary>Whether its state can merge with other daemons' in a pipeline that says <c>merge = on</c> (<see cref="StateMergesAttribute"/>).</summary>
    public bool StateMerges { get; }

    /// <summary>Whether it keeps something in its state from one message to the next (<see cref="KeepsStateAttribute"/>).</summary>
    public bool KeepsState { get; }

    /// <summary>
    /// Whether it brings in text from outside the pipeline (<see cref="UntrustedAttribute"/>), so what it makes is
    /// trusted with nothing verified before it unless its line's <c>@trust</c> says otherwise (Q368).
    /// </summary>
    public bool Untrusted { get; }

    /// <summary>Whether it follows instructions in the text it's given (<see cref="FollowsInstructionsAttribute"/>, Q856).</summary>
    public bool FollowsInstructions { get; }

    /// <summary>
    /// How sensitive what it makes is by its own nature (<see cref="SensitivityAttribute"/>, Q840), or
    /// <see cref="Sensitivity.Unmarked"/> if it doesn't say. Its line's <c>@sensitivity</c> can raise it.
    /// </summary>
    public Sensitivity Sensitivity { get; }

    /// <summary>Whether its messages arrive with ancestors from another pipeline, which <c>fam.X</c> may name (<see cref="BringsFamilyAttribute"/>).</summary>
    public bool BringsFamily { get; }

    /// <summary>Whether the modules below it never drop its messages (<see cref="LosslessAttribute"/>, Q447).</summary>
    public bool Lossless { get; }

    /// <summary>
    /// Whether it only passes on the messages it receives, as they are, making none of its own: a passthrough, or a
    /// module that emits its input and declares nothing else. Then <c>@trust</c> has nothing to narrow (Q366).
    /// </summary>
    public bool OnlyPassesOn => !IsSource && (IsPassthrough || EmitsInput) && Emits.Count == 0;

    private readonly List<(Type Type, PropertyInfo? When)> _emitsWhen;

    /// <summary>
    /// The message types it emits with these parameters: all it declares, leaving out those whose
    /// <see cref="EmitsAttribute.When"/> parameter is off.
    /// </summary>
    public IReadOnlyList<Type> EmitsWith(object? parameters) =>
        parameters is not null && _emitted?.Invoke(parameters) is { } emitted
            ? emitted
            : _emitsWhen.All(e => e.When is null)
            ? Emits
            : [.. _emitsWhen.Where(e => e.When is null || (parameters is not null && e.When.GetValue(parameters) is true)).Select(e => e.Type)];

    /// <summary>
    /// Whether, with these parameters, it brings in text from outside: always for an <see cref="UntrustedAttribute"/>
    /// inflection, and as <see cref="IUntrustedByParameters{TParameters}"/> says for one whose parameters decide (Q750).
    /// </summary>
    public bool UntrustedWith(object? parameters) =>
        Untrusted || (parameters is not null && _untrustedWith?.Invoke(parameters) is true);

    /// <summary>
    /// Where, with these parameters, it lets something of a message out of the pipeline, as its class says
    /// (<see cref="IHasExit{TParameters}"/>), or for one that doesn't, as far as what it declares tells
    /// (<see cref="Exit.Undeclared"/>).
    /// </summary>
    /// <param name="parameters">Its parameters record.</param>
    /// <param name="forErrors">Whether it's an error it would let out, rather than another message.</param>
    public Exit ExitWith(object? parameters, bool forErrors) =>
        parameters is not null && _exitWith is { } exit ? exit(parameters, forErrors) : _undeclaredExit;

    /// <summary>
    /// The files that, with these parameters, it makes messages from, as its class says
    /// (<see cref="IReadsFiles{TParameters}"/>), or <see cref="FilePlace.Unknown"/>.
    /// </summary>
    public FilePlace FilesWith(object? parameters) =>
        parameters is not null && _filesWith is { } files ? files(parameters) : FilePlace.Unknown;

    /// <summary>Whether its parameters can rule it out (<see cref="IChosenByParameters{TParameters}"/>).</summary>
    public bool IsChosenByParameters => WhyNot is not null;

    /// <summary>
    /// Whether its <see cref="IChosenByParameters{TParameters}.WhyNot"/> is asked for every message, even when the
    /// parameters are the same for each (<see cref="ChosenForEachMessageAttribute"/>).
    /// </summary>
    public bool ChosenForEachMessage { get; }

    internal Func<object?, AModule> Create { get; }

    /// <summary>The inflection's <see cref="IChosenByParameters{TParameters}.WhyNot"/>, taking its parameters record.</summary>
    internal Func<object, Message, string?>? WhyNot { get; }

    /// <summary>The inflection's <see cref="IEmitsAtOnce{TParameters}.MostAtOnce"/>, taking its parameters record.</summary>
    internal Func<object, long?>? MostAtOnce { get; }

    // A call to the class's MostAtOnce, if it says how many messages it can emit at once.
    private static Func<object, long?>? FindMostAtOnce(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IEmitsAtOnce<>)) is not { } contract)
            return null;
        var argument = contract.GetGenericArguments()[0];
        var method = moduleType.GetMethod("MostAtOnce", BindingFlags.Public | BindingFlags.Static, [argument]);
        if (method is null || method.ReturnType != typeof(long?))
            return null;
        var parameters = Expression.Parameter(typeof(object), "parameters");
        var call = Expression.Call(method, Expression.Convert(parameters, argument));
        return Expression.Lambda<Func<object, long?>>(call, parameters).Compile();
    }

    // The inflection's IUntrustedByParameters.BringsInOutsideText, taking its parameters record.
    private readonly Func<object, bool>? _untrustedWith;

    private static Func<object, bool>? FindUntrustedWith(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IUntrustedByParameters<>)) is not { } contract)
            return null;
        var argument = contract.GetGenericArguments()[0];
        var method = moduleType.GetMethod("BringsInOutsideText", BindingFlags.Public | BindingFlags.Static, [argument]);
        if (method is null || method.ReturnType != typeof(bool))
            return null;
        var parameters = Expression.Parameter(typeof(object), "parameters");
        var call = Expression.Call(method, Expression.Convert(parameters, argument));
        return Expression.Lambda<Func<object, bool>>(call, parameters).Compile();
    }

    // The inflection's IHasExit.ExitWith, taking its parameters record, and its exit if it has none.
    private readonly Func<object, bool, Exit>? _exitWith;
    private readonly Exit _undeclaredExit;

    private static Func<object, bool, Exit>? FindExitWith(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IHasExit<>)) is not { } contract)
            return null;
        var argument = contract.GetGenericArguments()[0];
        var method = moduleType.GetMethod("ExitWith", BindingFlags.Public | BindingFlags.Static, [argument, typeof(bool)]);
        if (method is null || method.ReturnType != typeof(Exit))
            return null;
        var parameters = Expression.Parameter(typeof(object), "parameters");
        var forErrors = Expression.Parameter(typeof(bool), "forErrors");
        var call = Expression.Call(method, Expression.Convert(parameters, argument), forErrors);
        return Expression.Lambda<Func<object, bool, Exit>>(call, parameters, forErrors).Compile();
    }

    // The inflection's IReadsFiles.FilesWith, taking its parameters record.
    private readonly Func<object, FilePlace>? _filesWith;

    private static Func<object, FilePlace>? FindFilesWith(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IReadsFiles<>)) is not { } contract)
            return null;
        var argument = contract.GetGenericArguments()[0];
        var method = moduleType.GetMethod("FilesWith", BindingFlags.Public | BindingFlags.Static, [argument]);
        if (method is null || method.ReturnType != typeof(FilePlace))
            return null;
        var parameters = Expression.Parameter(typeof(object), "parameters");
        var call = Expression.Call(method, Expression.Convert(parameters, argument));
        return Expression.Lambda<Func<object, FilePlace>>(call, parameters).Compile();
    }

    // The inflection's IEmitsByParameters.Emitted, taking its parameters record.
    private readonly Func<object, IReadOnlyList<Type>?>? _emitted;

    // A call to the class's Emitted, if its parameters say what it emits (library-expansion.md, Q714).
    private static Func<object, IReadOnlyList<Type>?>? FindEmitted(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IEmitsByParameters<>)) is not { } contract)
            return null;
        var argument = contract.GetGenericArguments()[0];
        var method = moduleType.GetMethod("Emitted", BindingFlags.Public | BindingFlags.Static, [argument]);
        if (method is null || method.ReturnType != typeof(IReadOnlyList<Type>))
            return null;
        var parameters = Expression.Parameter(typeof(object), "parameters");
        var call = Expression.Call(method, Expression.Convert(parameters, argument));
        return Expression.Lambda<Func<object, IReadOnlyList<Type>?>>(call, parameters).Compile();
    }

    /// <summary>
    /// Offers a running instance new parameters (<see cref="IReconfigurable{TParameters}"/>), or null if the class
    /// can't take them.
    /// </summary>
    internal Func<AModule, object?, object?, bool>? Reconfigure { get; }

    /// <summary>
    /// The generic interface a module's class implements for its parameters record, such as
    /// <c>IChosenByParameters&lt;TParameters&gt;</c>, taking that record or one it derives from; null if it has none.
    /// </summary>
    /// <param name="moduleType">The module's class.</param>
    /// <param name="parametersType">Its parameters record, or null if it takes none.</param>
    /// <param name="contract">The interface's generic definition, such as <c>typeof(IReconfigurable&lt;&gt;)</c>.</param>
    internal static Type? FindContract(Type moduleType, Type? parametersType, Type contract) =>
        parametersType is null
            ? null
            : moduleType.GetInterfaces().FirstOrDefault(i =>
                i.IsGenericType
                && i.GetGenericTypeDefinition() == contract
                && i.GetGenericArguments()[0].IsAssignableFrom(parametersType));

    // The bool parameter an [Emits(When = ...)] names.
    private static PropertyInfo SwitchFor(Type moduleType, Type? parametersType, EmitsAttribute emits)
    {
        var property = parametersType?.GetProperty(emits.When!, BindingFlags.Public | BindingFlags.Instance);
        if (property is null || property.PropertyType != typeof(bool))
        {
            throw new ArgumentException(
                $"{moduleType.Name} emits {emits.MessageType.Name} when {emits.When} is on, but {emits.When} isn't a bool parameter of {parametersType?.Name ?? "its (missing) parameters"}.");
        }
        return property;
    }

    private static bool DerivesFrom(Type type, Type genericBase)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == genericBase)
                return true;
        }
        return false;
    }

    private static Type? FindInputType(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(AInflection<>))
                return current.GetGenericArguments()[0];
        }
        return null;
    }

    // A call to the class's ParametersChanged, if it takes new parameters of its record's type.
    private static Func<AModule, object?, object?, bool>? FindReconfigure(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IReconfigurable<>)) is not { } contract)
            return null;

        var module = Expression.Parameter(typeof(AModule), "module");
        var old = Expression.Parameter(typeof(object), "old");
        var next = Expression.Parameter(typeof(object), "next");
        var argument = contract.GetGenericArguments()[0];
        var call = Expression.Call(
            Expression.Convert(module, contract),
            contract.GetMethod(nameof(IReconfigurable<object>.ParametersChanged))!,
            Expression.Convert(old, argument),
            Expression.Convert(next, argument));
        var hook = Expression.Lambda<Func<AModule, object?, object?, bool>>(call, module, old, next).Compile();
        // Only an instance of this class can take them; one made from an older copy of a reloaded plugin can't.
        return (instance, before, after) => moduleType.IsInstanceOfType(instance) && before is not null && after is not null && hook(instance, before, after);
    }

    // Finds the class's WhyNot for its parameters, whether it's written as a public method or an explicit interface
    // implementation, and compiles a call to it.
    private static Func<object, Message, string?>? FindWhyNot(Type moduleType, Type? parametersType)
    {
        if (FindContract(moduleType, parametersType, typeof(IChosenByParameters<>)) is not { } contract)
            return null;

        var argument = contract.GetGenericArguments()[0];
        var method = moduleType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .FirstOrDefault(m =>
                (m.Name == "WhyNot" || m.Name.EndsWith(".WhyNot", StringComparison.Ordinal))
                && m.ReturnType == typeof(string)
                && m.GetParameters() is [var first, var second]
                && first.ParameterType == argument
                && second.ParameterType == typeof(Message));
        if (method is null)
            return null;

        var parameters = Expression.Parameter(typeof(object), "parameters");
        var message = Expression.Parameter(typeof(Message), "message");
        var call = Expression.Call(method, Expression.Convert(parameters, argument), message);
        return Expression.Lambda<Func<object, Message, string?>>(call, parameters, message).Compile();
    }
}
