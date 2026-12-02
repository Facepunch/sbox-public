using System.Threading;

namespace Sandbox.Engine.Shaders;

public static class ShaderCompile
{
	/// <summary>
	/// The results of a shader compile
	/// </summary>
	public class Results
	{
		/// <summary>
		/// True if the shader was compiled successfully. False indicates an error
		/// occurred. You can dig deeper into why in Programs.
		/// </summary>
		public bool Success { get; set; }

		/// <summary>
		/// If true then this compile was skipped because nothing changed
		/// </summary>
		public bool Skipped { get; set; }

		/// <summary>
		/// If successful, this contains the actual resource-encoded bytes of the
		/// shader compile.
		/// </summary>
		public byte[] CompiledShader { get; set; }

		/// <summary>
		/// The results of an individual shader program compile (PS, VS etc)
		/// </summary>
		public class Program
		{
			/// <summary>
			/// The identifier for this program
			/// </summary>
			public string Name { get; set; }

			/// <summary>
			/// How many combos had to be compiled for this program. This is Static * Dynamic.
			/// </summary>
			public int ComboCount { get; set; }

			/// <summary>
			/// The full pre-processed source for this shader
			/// </summary>
			public string Source { get; set; }

			/// <summary>
			/// True if this was compiled successfully
			/// </summary>
			public bool Success { get; set; }

			/// <summary>
			/// Shader compile output, warnings and errors
			/// </summary>
			public List<string> Output { get; set; }

			internal void Log( string line )
			{
				Output ??= new List<string>();
				Output.Add( line );
			}
		}

		public List<Program> Programs { get; set; } = new List<Program>();

		/// <summary>
		/// Compiled by the Slang route, as every shader is: a <c>.shader</c> into its SLGC <c>.shader_c</c>, or a <c>.slang</c>
		/// module or header, which compiles only through the shaders that use it (nothing written). The editor's project
		/// compile follows it.
		/// </summary>
		internal bool Slang { get; init; }
	}


	/// <summary>
	/// Compile a shader from a filename ("/folder/file.shader"): every <c>.shader</c> compiles with Slang into its SLGC
	/// <c>.shader_c</c> beside it (<see cref="Borealis.Backend.OfflineShaders.CompileGameShaderAsync"/>), a VFX one as the module
	/// it converts to (<see cref="Sandbox.ShaderCompiler.ShaderFormat.ModuleText"/>; one the converter refuses fails with the
	/// reason). Skipped when its compile is current. A <c>.slang</c> module or <c>.slangh</c> header compiles only through the
	/// shaders that use it: nothing is written.
	/// </summary>
	internal static async Task<Results> Compile( string absoluteFilePath, string relativeFilePath, ShaderCompileOptions compileOptions, CancellationToken token )
	{
		if ( !absoluteFilePath.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			return new Results { Success = true, Skipped = true, Slang = true };

		var program = new Results.Program { Name = "Slang" };
		var game = System.IO.Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );
		var outcome = await Borealis.Backend.OfflineShaders.CompileGameShaderAsync( game, absoluteFilePath, line =>
		{
			lock ( program ) program.Log( line );
			if ( compileOptions.ConsoleOutput ) Console.WriteLine( line );
		} );
		token.ThrowIfCancellationRequested();

		program.Success = outcome is not Sandbox.ShaderCompiler.OfflineResult.Failed;
		var output = Sandbox.ShaderCompiler.SlangOutput.PathOf( absoluteFilePath );
		return new Results
		{
			Success = program.Success,
			Skipped = outcome is Sandbox.ShaderCompiler.OfflineResult.UpToDate or Sandbox.ShaderCompiler.OfflineResult.Skipped,
			CompiledShader = outcome is Sandbox.ShaderCompiler.OfflineResult.Compiled && System.IO.File.Exists( output ) ? await System.IO.File.ReadAllBytesAsync( output, token ) : null,
			Programs = [program],
			Slang = true,
		};
	}

	// Where shader includes are read from: Assets doesn't contain all projects in the editor
	internal static BaseFileSystem FileSystem => EngineFileSystem.Mounted ?? EngineFileSystem.Assets;
}
