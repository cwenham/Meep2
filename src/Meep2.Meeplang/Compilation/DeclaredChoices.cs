using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using Meep2.Meeplang.Syntax;

namespace Meep2.Meeplang.Compilation;

/// <summary>
/// The sets of choices a pipeline declares with <c>choices</c> (Q927). Each is made into a .NET enumeration, so its
/// choices are read, compared, shown and saved as any other enumeration's are.
/// </summary>
/// <param name="sets">Each set's enumeration, by its name.</param>
internal sealed class DeclaredChoices(IReadOnlyDictionary<string, Type> sets)
{
    // The enumerations made so far, so the same declaration is the same type each time a pipeline is loaded or changed.
    // Weak, so one no pipeline uses any more can be unloaded.
    private static readonly Dictionary<string, WeakReference<Type>> s_made = new(StringComparer.Ordinal);

    /// <summary>No sets.</summary>
    public static readonly DeclaredChoices None = new(new Dictionary<string, Type>());

    /// <summary>The sets' names, and the names of the choices in them, for suggestions.</summary>
    public IEnumerable<string> Names => sets.Keys.Concat(sets.Values.SelectMany(set => Choices.Names(set))).Distinct(StringComparer.Ordinal);

    /// <summary>The set of this name.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out Type? choices) => sets.TryGetValue(name, out choices);

    /// <summary>The sets with a choice of this name, in any case.</summary>
    public IReadOnlyList<Type> With(string choice) => [.. sets.Values.Where(set => Choices.TryRead(set, choice, out _))];

    /// <summary>The enumeration a <c>choices</c> line declares, whose names have to differ in more than case.</summary>
    public static Type Make(ChoicesSyntax declared)
    {
        var key = string.Join('\0', declared.Choices.Select(c => c.Name).Prepend(declared.Name));
        lock (s_made)
        {
            if (s_made.TryGetValue(key, out var made) && made.TryGetTarget(out var type))
                return type;
            foreach (var gone in s_made.Where(m => !m.Value.TryGetTarget(out _)).Select(m => m.Key).ToList())
                s_made.Remove(gone);
            type = Emit(declared);
            s_made[key] = new WeakReference<Type>(type);
            return type;
        }
    }

    private static Type Emit(ChoicesSyntax declared)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Meep2.Choices." + declared.Name), AssemblyBuilderAccess.RunAndCollect);
        var choices = assembly.DefineDynamicModule("Choices").DefineEnum(declared.Name, TypeAttributes.Public, typeof(int));
        for (var i = 0; i < declared.Choices.Count; i++)
            choices.DefineLiteral(declared.Choices[i].Name, i);
        return choices.CreateType();
    }
}
