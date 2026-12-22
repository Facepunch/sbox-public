using static Facepunch.Constants;

namespace Facepunch.Steps;

internal static class BuildShaders
{
	internal static void Seed()
	{
		// Persistent runners keep compiled content. Seed a missing core set, but don't download
		// a manifest just to replace a warm set. The compiler checks every input either way.
		if ( NeedsSeed() )
		{
			if ( new DownloadPublicArtifacts( shadersOnly: true ).Run() == ExitCode.Success )
				GitHubActions.Note( "seeded from published shaders" );
			else
				Log.Warning( "Couldn't download the published shaders, compiling them all." );
		}
	}

	private static bool NeedsSeed()
	{
		var root = Path.Combine( "game", "core", "shaders" );
		return Directory.EnumerateFiles( root, "*.shader", SearchOption.AllDirectories )
			.Any( source => !File.Exists( source + "_c" ) );
	}

	internal static bool Verify( string gameDir )
	{
		var tool = Path.Combine( gameDir, "bin", "managed", OperatingSystem.IsWindows() ? "ShaderCompiler.exe" : "ShaderCompiler" );
		return Utility.RunProcess( tool, "-verify-drawing", gameDir ) && CheckShaderIncludes.Check( Directory.GetCurrentDirectory() );
	}
}
