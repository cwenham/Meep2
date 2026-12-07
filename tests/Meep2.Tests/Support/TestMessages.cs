using Meep2.SDK.Messages;

namespace Meep2.Tests.Support;

public sealed record Number(int Value) : Message;

public sealed record Word(string Value) : Message;

/// <summary>A message with a double, as a C# module might emit.</summary>
public sealed record Reading(double Value) : Message;

/// <summary>Something with corners, for testing how <c>is</c> narrows to an interface (Q479).</summary>
public interface IHasCorners
{
    int Corners { get; }
}

/// <summary>A base for shapes, for testing how <c>is</c> narrows to a base type (Q479).</summary>
public abstract record Shape : Message;

public sealed record Square(int Side) : Shape, IHasCorners
{
    public int Corners => 4;
}

public sealed record Circle(int Radius) : Shape;
