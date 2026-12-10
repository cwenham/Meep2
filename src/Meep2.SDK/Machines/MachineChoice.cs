using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.SDK.Machines;

/// <summary>
/// The model a verb's parameter names, from the <c>machine</c> blocks the pipeline has: by name on the verb's line, as
/// in <c>Change RadioCD</c> or <c>Change "RadioCD"</c>, or worked out from each message, as <c>Change msg.Kind</c>.
/// A parameter of this type takes one.
/// </summary>
public abstract class MachineChoice
{
    /// <summary>Every model it can choose: the one it names, or all the pipeline has, for one chosen by the message.</summary>
    public abstract IReadOnlyList<MachineModel> Models { get; }

    /// <summary>The model for a message.</summary>
    /// <exception cref="EvaluationException">The message names a model the pipeline doesn't have, or none.</exception>
    public abstract MachineModel For(Message message);

    /// <summary>Always this model.</summary>
    public static MachineChoice Of(MachineModel model) => new Fixed(model ?? throw new ArgumentNullException(nameof(model)));

    /// <summary>The model whose name a computed value gives, from <paramref name="models"/>.</summary>
    public static MachineChoice ByName(Computed<string> name, IReadOnlyList<MachineModel> models) =>
        new Named(name ?? throw new ArgumentNullException(nameof(name)), models ?? throw new ArgumentNullException(nameof(models)));

    private sealed class Fixed(MachineModel model) : MachineChoice
    {
        public override IReadOnlyList<MachineModel> Models { get; } = [model];

        public override MachineModel For(Message message) => model;

        public override string ToString() => model.Name;
    }

    private sealed class Named(Computed<string> name, IReadOnlyList<MachineModel> models) : MachineChoice
    {
        private readonly Dictionary<string, MachineModel> _byName = models.ToDictionary(m => m.Name, StringComparer.Ordinal);

        public override IReadOnlyList<MachineModel> Models => models;

        public override MachineModel For(Message message)
        {
            var chosen = name.Evaluate(message);
            if (string.IsNullOrEmpty(chosen))
                throw new EvaluationException($"{name} named no machine.");
            return _byName.TryGetValue(chosen, out var model)
                ? model
                : throw new EvaluationException($"There's no machine called {chosen}; the pipeline has {(models.Count == 0 ? "none" : string.Join(", ", models.Select(m => m.Name)))}.");
        }

        public override string ToString() => name.ToString() ?? "";
    }
}
