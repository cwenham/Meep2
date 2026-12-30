namespace Meep2.SDK.Modules;

/// <summary>
/// On a module that keeps something in its state (<see cref="ModuleContext.State"/>) from one message to the next, so the
/// loader can say when that state won't be saved: a module that has taken a grave message keeps its state only in memory
/// (sensitivity.md, Q854). The state is kept or not whether or not the module says this.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class KeepsStateAttribute : Attribute;
