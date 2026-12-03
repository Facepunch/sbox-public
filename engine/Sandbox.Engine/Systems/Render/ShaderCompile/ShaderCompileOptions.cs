namespace Sandbox.Engine.Shaders;

/// <summary>
/// Options used when compiling a shader
/// </summary>
public struct ShaderCompileOptions
{
	public bool SingleThreaded { get; set; }
	public bool ForceRecompile { get; set; }

	/// <summary>
	/// Most combos to compile at once. 0 picks from the core count and free memory.
	/// </summary>
	public int MaxThreads { get; set; }

	/// <summary>
	/// Write to console. Used when running from the command line.
	/// </summary>
	public bool ConsoleOutput { get; set; }

	/// <summary>
	/// Not used: shaders compile with Slang (<c>ShaderCompiler -slang --dump-spirv</c> writes SPIR-V for
	/// <c>SboxBuild shader-stats</c>). Kept so code that sets it still builds.
	/// </summary>
	public string SpirvDumpPath { get; set; }
}
