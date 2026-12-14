using static Facepunch.Constants;

namespace Facepunch.Steps;

internal class BuildShaders( bool seed = false )
{
	internal ExitCode Run()
	{
		// Persistent runners keep compiled content. Seed a missing core set, but don't download
		// a manifest just to replace a warm set. The compiler checks every input either way.
		if ( seed && NeedsSeed() )
		{
			if ( new DownloadPublicArtifacts( shadersOnly: true ).Run() == ExitCode.Success )
				GitHubActions.Note( "seeded from published shaders" );
			else
				Log.Warning( "Couldn't download the published shaders, compiling them all." );
		}

		return Compile();
	}

	private static bool NeedsSeed()
	{
		var root = Path.Combine( "game", "core", "shaders" );
		return Directory.EnumerateFiles( root, "*.shader", SearchOption.AllDirectories )
			.Any( source => !File.Exists( source + "_c" ) );
	}

	private ExitCode Compile() => BuildDisplay.Run( "Build shaders", () =>
	{
		try
		{
			string rootDir = Directory.GetCurrentDirectory();
			string gameDir = Path.Combine( rootDir, "game" );
			// Named for the assembly, which is cased: Windows did not care, Linux does. The apphost
			// carries no extension there either.
			string shaderCompilerPath = Path.Combine( gameDir, "bin", "managed",
				OperatingSystem.IsWindows() ? "ShaderCompiler.exe" : "ShaderCompiler" );

			// Verify shader compiler exists
			if ( !File.Exists( shaderCompilerPath ) )
			{
				Log.Error( $"Error: Shader compiler executable not found at {shaderCompilerPath}" );
				return ExitCode.Failure;
			}

			CompileSlang( shaderCompilerPath, gameDir );
			return CheckShaderIncludes.Check( rootDir ) ? ExitCode.Success : ExitCode.Failure;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Shader compilation failed with error: {ex}" );
			return ExitCode.Failure;
		}
	} );

	/// <summary>
	/// Borealis's Slang shaders compiled offline (<c>name.shader_c</c> beside each Slang <c>.shader</c>): every surface and pass module,
	/// so a fresh build or install runs no Slang in game (docs/reference/borealis-slang-materials.md). Only those whose inputs
	/// changed compile. A failure only warns: Borealis.Vulkan compiles what's missing in game.
	/// </summary>
	void CompileSlang( string shaderCompilerPath, string gameDir )
	{
		BuildDisplay.Status( "Compile Slang shaders" );
		var success = Utility.RunProcess( shaderCompilerPath, "-slang", gameDir, onDataReceived: ( sender, e ) =>
		{
			if ( e.Data == null ) return;
			if ( !BuildDisplay.IsActive ) Log.Info( e.Data );
			if ( e.Data.StartsWith( "Slang offline:", StringComparison.Ordinal ) ) GitHubActions.Note( e.Data );
		} );

		if ( !success ) Log.Warning( "Some Slang shaders didn't compile offline; Borealis.Vulkan compiles those in game." );
	}
}
