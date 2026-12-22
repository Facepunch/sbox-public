using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// The shader corpus gate (docs/reference/shader-api.md, "The corpus"): <c>ShaderCompiler -slang-corpus</c> compiles every
/// core shader, the BorealisLab surfaces and the corpus folders' published Slang shaders and package <c>.shader_c</c>
/// files with this build's shader library and compiler, and fails when one the baseline
/// (<c>engine/Tests/ShaderCorpus/baseline.tsv</c>) has compiling doesn't now. The corpus folders come from
/// <c>--corpus</c> or the <c>SBOX_SHADER_CORPUS</c> variable (folders separated by <c>;</c>); without them, only the core
/// shaders and the lab's surfaces are checked. A corpus folder that isn't there or holds no shaders fails the run, as does a
/// baseline entry of the core shaders, the lab's surfaces or a given folder that's gone. <c>--require-packages</c> (or
/// <c>SBOX_SHADER_CORPUS_REQUIRED=1</c>) is for runners that must check packages: it also fails without corpus folders,
/// without a package <c>.shader_c</c> in them, or without package entries in the baseline. On a pull request (<c>--pull-request</c>) it runs only when the shader
/// library or compiler changes. <c>--update</c> writes the results as the new baseline.
/// </summary>
internal class ShaderCorpus( string[] corpus, bool update, bool pullRequest, bool requirePackages = false )
{
	internal static bool PackagesRequired => Environment.GetEnvironmentVariable( "SBOX_SHADER_CORPUS_REQUIRED" ) == "1";

	/// <summary>What can change whether a shader compiles: the library, the compiler, Slang and the corpus's own files.</summary>
	static readonly string[] CompilerPaths =
	[
		"game/core/shaders/", "engine/Borealis.Slang/", "engine/Borealis.Backend/ShaderCorpus.cs", "engine/Borealis.Backend/OfflineShaders.cs",
		"engine/Borealis.ShaderRuntime/", "engine/Borealis.Shaders/", "engine/Borealis.Content/", "engine/Borealis.Backend/PassModules.Export.cs",
		"engine/Launcher/BorealisLab/Surfaces/", "engine/Tests/ShaderCorpus/", "engine/Tools/SboxBuild/Steps/ShaderCorpus.cs",
		"src/thirdparty/slang/", "game/bin/win64/slang", "game/bin/linuxsteamrt64/libslang",
	];

	// The corpus reads sources and writes to its own .source2/borealiscorpus directory.
	// Finish the PR diff before content seeding can fetch Git history. Wait for both
	// processes even on failure so nothing is still compiling when the step exits.
	internal ExitCode RunWithContent( Func<ExitCode> waitForNative = null )
	{
		var runCorpus = !pullRequest || Changed();
		var stage = runCorpus ? "Content and shader corpus" : "Content";
		GitHubActions.Title = GitHubActions.Title is { } title ? $"{title} + {stage}" : stage;

		return BuildDisplay.Run( stage, () =>
		{
			var content = new BuildContent( null, false, seed: true );
			// Only the content worker loads engine DLLs. The corpus uses the managed
			// compiler and Slang, which are ready before the native linker finishes.
			ExitCode BuildAssets()
			{
				if ( waitForNative is not null && waitForNative() != ExitCode.Success )
				{
					GitHubActions.Note( "content skipped (native build failed)" );
					return ExitCode.Failure;
				}

				return Timed( "content", content.Run );
			}

			if ( !runCorpus ) return BuildAssets();

			// Content inventory regenerates record_offsets.slangh when stale. Finish
			// that write before the corpus can read the same shader include.
			var game = Path.Combine( Directory.GetCurrentDirectory(), "game" );
			if ( !Utility.RunProcess( CompilerPath( game ), "-records", game ) )
				return ExitCode.Failure;

			var build = Task.Run( BuildAssets );
			var check = Task.Run( () => Timed( "shader corpus", Compile ) );
			var results = Task.WhenAll( build, check ).GetAwaiter().GetResult();
			return results.All( result => result == ExitCode.Success ) ? ExitCode.Success : ExitCode.Failure;
		} );

		static ExitCode Timed( string name, Func<ExitCode> run )
		{
			var timer = System.Diagnostics.Stopwatch.StartNew();
			var result = ExitCode.Failure;
			try
			{
				result = run();
				return result;
			}
			finally
			{
				var status = result == ExitCode.Success ? "" : " failed";
				GitHubActions.Note( $"{name}{status} {timer.Elapsed.TotalSeconds:F0}s" );
			}
		}
	}

	internal ExitCode Run() => BuildDisplay.Run( "Shader corpus", () =>
		pullRequest && !Changed() ? ExitCode.Success : Compile() );

	private static string CompilerPath( string game ) => Path.Combine( game, "bin", "managed", OperatingSystem.IsWindows() ? "ShaderCompiler.exe" : "ShaderCompiler" );

	private ExitCode Compile()
	{
		var root = Directory.GetCurrentDirectory();
		var game = Path.Combine( root, "game" );
		var compiler = CompilerPath( game );
		if ( !File.Exists( compiler ) )
		{
			Log.Error( $"No shader compiler at {compiler}: build managed first" );
			return ExitCode.Failure;
		}

		var folders = corpus.Length > 0 ? corpus : (Environment.GetEnvironmentVariable( "SBOX_SHADER_CORPUS" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		if ( folders.Length == 0 && !requirePackages ) Log.Warning( "No corpus folders (--corpus or SBOX_SHADER_CORPUS): checking the core shaders and the lab's surfaces only." );

		var baseline = Path.Combine( root, "engine", "Tests", "ShaderCorpus", "baseline.tsv" );
		var results = Path.Combine( game, ".source2", "borealiscorpus", "results.tsv" );
		var arguments = $"-slang-corpus --baseline \"{baseline}\" --results \"{results}\"{string.Concat( folders.Select( f => $" --corpus \"{Path.GetFullPath( f )}\"" ) )}{(update ? " --update" : "")}{(requirePackages ? " --require-packages" : "")}";
		var success = Utility.RunProcess( compiler, arguments, game, onDataReceived: ( _, e ) =>
		{
			if ( e.Data is null ) return;
			Log.Info( e.Data );
			if ( e.Data.StartsWith( "BREAK ", StringComparison.Ordinal ) ) GitHubActions.Error( "Shader corpus break", e.Data[6..] );
			if ( e.Data.StartsWith( "MISSING ", StringComparison.Ordinal ) ) GitHubActions.Error( "Shader corpus inventory", e.Data[8..] );
			if ( e.Data.StartsWith( "Shader corpus: ", StringComparison.Ordinal ) && e.Data.Contains( " breaks" ) ) GitHubActions.Note( e.Data["Shader corpus: ".Length..] );
		} );

		if ( success ) return ExitCode.Success;
		Log.Error( $"A shader that compiled no longer does, a baseline shader is gone, or the corpus's folders or packages are missing (results in {results}). Fix it, or raise the shader API level with a shim (docs/reference/shader-api.md); if the change is meant, run shader-corpus --update and commit the baseline." );
		return ExitCode.Failure;
	}

	/// <summary>Whether the pull request changes the shader library or compiler; true when git can't say.</summary>
	static bool Changed()
	{
		var diffBase = Utility.PrDiffBase();
		if ( diffBase is null ) return true;

		var files = new List<string>();
		if ( !Utility.RunProcess( "git", $"diff --name-only --no-renames --no-ext-diff {diffBase} HEAD", onDataReceived: ( _, e ) =>
		{
			if ( !string.IsNullOrWhiteSpace( e.Data ) ) files.Add( e.Data.Trim().Replace( '\\', '/' ) );
		} ) ) return true;

		var touched = files.Where( f => CompilerPaths.Any( p => f.StartsWith( p, StringComparison.OrdinalIgnoreCase ) ) ).ToArray();
		if ( touched.Length == 0 )
		{
			Log.Summary( "Shader corpus skipped because its inputs are unchanged." );
			GitHubActions.Note( "shader corpus skipped (inputs unchanged)" );
			return false;
		}

		Log.Info( $"Shader corpus inputs changed: {string.Join( ", ", touched.Take( 5 ) )}{(touched.Length > 5 ? ", ..." : "")}" );
		return true;
	}
}
