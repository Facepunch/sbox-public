namespace Sandbox.ShaderCompiler;

/// <summary>
/// Where a compile's Slang requests go among the others: background (warming) until something waits for it, then
/// <see cref="Urgent"/>, which moves its requests still queued ahead of every background one. Null, for a compile, is urgent.
/// </summary>
public sealed class CompilePriority
{
	volatile bool urgent;

	/// <summary>Whether something waits for the compile. Set, a compile thread running one of its requests as a background one is raised (<see cref="Slang.SlangWorkers.Raised"/>).</summary>
	public bool Urgent
	{
		get => urgent;
		set
		{
			var raised = value && !urgent;
			urgent = value;
			if ( raised ) Slang.SlangWorkers.Raised( this );
		}
	}

	/// <summary>
	/// Whether its requests go before other background ones while nothing waits for them (<see cref="Leading"/>): what a map's
	/// first frames draw, compiled as its package mounts, ahead of the other packages' guesses at what theirs draw.
	/// </summary>
	public bool Leads { get; private init; }

	/// <summary>A background compile's priority, to raise when something comes to wait for it.</summary>
	public static CompilePriority Background() => new();

	/// <summary>A background compile that goes before the other background ones (<see cref="Leads"/>), to raise as <see cref="Background"/>'s.</summary>
	public static CompilePriority Leading() => new() { Leads = true };
}
