namespace Borealis.ShaderRuntime;

/// <summary>Original module and local includes retained for recompilation by a future engine. Never decoded by drawing.</summary>
public sealed class ShaderSourceBundle
{
	/// <summary>The shader language API level required by these sources.</summary>
	public int ApiLevel { get; init; }

	/// <summary>The module first, then included files, with paths relative to the module's directory.</summary>
	public IReadOnlyList<(string Name, string Text)> Files { get; init; } = [];
}

/// <summary>Executable shader data targets a different runtime format or binding ABI.</summary>
public sealed class ShaderVersionException : InvalidOperationException
{
	/// <summary>Identify the incompatible shader and version field.</summary>
	public ShaderVersionException( string name, string field )
		: base( $"Precompiled shader '{name ?? "<memory>"}' has incompatible {field}. Rebuild the archive with compatible shader tools." ) { }

	internal ShaderVersionException( string name, string field, int actual, int expected )
		: this( name, $"{field} {actual} (expected {expected})" ) { }

	// The game can read the original SPIR-V from format 7. ABI failures never take that path.
	internal int? ArchiveVersion { get; init; }
}
