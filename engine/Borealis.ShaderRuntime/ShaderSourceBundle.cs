namespace Borealis.ShaderRuntime;

/// <summary>Original module and local includes retained for recompilation by a future engine. Never decoded by drawing.</summary>
public sealed class ShaderSourceBundle
{
	/// <summary>The shader language API level required by these sources.</summary>
	public int ApiLevel { get; init; }

	/// <summary>The module first, then included files, with paths relative to the module's directory.</summary>
	public IReadOnlyList<(string Name, string Text)> Files { get; init; } = [];
}

/// <summary>Executable shader data targets a different runtime format or binding ABI; source recovery may upgrade it.</summary>
public sealed class ShaderVersionException : InvalidOperationException
{
	/// <summary>Identify the incompatible shader and version field.</summary>
	public ShaderVersionException( string name, string field )
		: base( $"Precompiled shader '{name ?? "<memory>"}' {field} is incompatible. Rebuild it from its embedded source with the current shader tools." ) { }
}
