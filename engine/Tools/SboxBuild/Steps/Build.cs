using System.Diagnostics;
using static Facepunch.Constants;

namespace Facepunch.Steps;

internal static class Build
{
	internal static ExitCode Run(
		BuildConfiguration config = BuildConfiguration.Developer,
		bool clean = false,
		bool skipNative = false,
		bool skipManaged = false,
		bool pullRequest = false,
		bool prContent = false )
	{
		foreach ( var stage in GetStages( config, clean, skipNative, skipManaged, pullRequest, prContent ) )
		{
			if ( stage.Run() != ExitCode.Success )
				return ExitCode.Failure;
		}

		return ExitCode.Success;
	}

	internal static IEnumerable<(string Name, Func<ExitCode> Run)> GetStages(
		BuildConfiguration config = BuildConfiguration.Developer,
		bool clean = false,
		bool skipNative = false,
		bool skipManaged = false,
		bool pullRequest = false,
		bool prContent = false )
	{
		var content = prContent
			? new ShaderCorpus( [], update: false, pullRequest: true, requirePackages: ShaderCorpus.PackagesRequired )
			: null;
		var isPublicSource = IsPublicSourceDistribution();
		var shouldSkipNative = skipNative || isPublicSource || (pullRequest && PullRequestNative.TryDownload());

		if ( isPublicSource )
		{
			yield return ("Artifacts", () =>
			{
				Log.Info( "Detected public source distribution; downloading public artifacts and skipping native build." );
				return new DownloadPublicArtifacts().Run();
			}
			);
		}

		// Every build, whatever it skips: managed code builds and runs against game/bin/dotnet, and a
		// build that skips managed (a native one, the git hooks' restore) is followed by one that doesn't.
		// A Retail managed build also compiles ReadyToRun images, with that runtime build's crossgen2 (Windows only).
		yield return (".NET runtime", () => DownloadThirdParty.RestoreRuntime( withCompiler: config == BuildConfiguration.Retail && !skipManaged ));

		yield return ("Bindings", new InteropGen( skipNative: isPublicSource ).Run);

		if ( !shouldSkipNative )
		{
			// Public distributions skip this with the rest of the native build - they link
			// nothing, so they need no other third party binaries.
			yield return ("Dependencies", new DownloadThirdParty().Run);
			// The legacy shader include set, which engine2 embeds rather than it shipping as files
			yield return ("Shader packing", new ShaderProc().Run);
			// PRs pair Retail native binaries with the normal Developer managed build.
			var nativeConfig = pullRequest ? BuildConfiguration.Retail : config;
			yield return ("Solutions", new GenerateSolutions( nativeConfig ).Run);
			var native = new BuildNative( nativeConfig, clean );
			if ( !skipManaged && OperatingSystem.IsWindows() && Utility.IsCi() )
			{
				yield return ("Native and managed", () => CompileTogether( native, clean, config, content ));
				yield break;
			}
			yield return ("Native", native.Run);
		}

		// Only the project files, which Sandbox-Engine.slnx refers to: they need no C++ toolchain. build-native compiles them.
		if ( isPublicSource )
			yield return ("Native projects", new GenerateSolutions( config ).Run);

		if ( !skipManaged )
		{
			yield return ("Managed", new BuildManaged( clean, config, content is null ? null : () => content.RunWithContent() ).Run);
		}
	}

	// Both compilers need the generated bindings and restored dependencies. From here they
	// write separate outputs. Wait for both even if one fails and keep both timings in CI.
	private static ExitCode CompileTogether( BuildNative native, bool clean, BuildConfiguration config, ShaderCorpus content ) =>
		BuildDisplay.Run( "Build native and managed code", () =>
		{
			var timer = Stopwatch.StartNew();
			var nativeTask = Task.Run( () => (Result: native.Run(), Time: timer.Elapsed) );
			var managed = new BuildManaged( clean, config, content is null ? null :
				() => content.RunWithContent( () => nativeTask.GetAwaiter().GetResult().Result ) );
			var managedTask = Task.Run( () => (Result: managed.Run(), Time: timer.Elapsed) );
			var builds = Task.WhenAll( nativeTask, managedTask ).GetAwaiter().GetResult();
			var label = content is null ? "managed" : "managed including content checks";
			GitHubActions.Note( $"native {builds[0].Time.TotalSeconds:F0}s, {label} {builds[1].Time.TotalSeconds:F0}s" );
			return builds.All( build => build.Result == ExitCode.Success ) ? ExitCode.Success : ExitCode.Failure;
		} );

	internal static bool IsPublicSourceDistribution()
	{
		var repoRoot = Path.TrimEndingDirectorySeparator( Path.GetFullPath( Directory.GetCurrentDirectory() ) );
		var publicDir = Path.Combine( repoRoot, "public" );
		var steamworksDir = Path.Combine( repoRoot, "steamworks" );
		return !Directory.Exists( publicDir ) || !Directory.Exists( steamworksDir );
	}
}
