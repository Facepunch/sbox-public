namespace Sandbox.Generator;

/// <summary>
/// Selects the runtime that consumes the generated source.
/// </summary>
public enum CodeGenProfile
{
	/// <summary>
	/// Generate ordinary compiled C# with cached property delegates and precomputed string tokens.
	/// </summary>
	CSharp,

	/// <summary>
	/// Generate Breen declarations with rebindable property callbacks. Breen handles script reloads.
	/// </summary>
	Script
}
