namespace Borealis.Slang;

/// <summary>One stage of a pass module, compiled for some combo values.</summary>
public sealed class CompiledPassStage
{
	/// <summary>The stage: SPIR-V, bindings, <c>$Globals</c>, vertex inputs, specialization constants.</summary>
	public CompiledStage Stage { get; init; }

	/// <summary>Thread group size of a compute stage; zeros otherwise.</summary>
	public (int X, int Y, int Z) ThreadGroupSize { get; init; }

	/// <summary>Every file the compile read.</summary>
	public IReadOnlyList<string> Dependencies { get; init; } = [];

	/// <summary>Compile time, or the cache lookup's.</summary>
	public double Milliseconds { get; init; }

	/// <summary>Whether it came from the compiler's disk cache.</summary>
	public bool FromCache { get; init; }

	/// <summary>Whether it came from its module's offline compile archive, which build-shaders makes.</summary>
	public bool Offline { get; init; }
}
