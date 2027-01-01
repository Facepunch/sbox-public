using System;
using System.Diagnostics;
using System.CommandLine;
using System.CommandLine.Invocation;
using Facepunch.Steps;
using static Facepunch.Constants;

namespace Facepunch;

/// <summary>
/// Main entry point for the SboxBuild tool
/// </summary>
internal class Program
{
	static int Main( string[] args )
	{
		var rootCommand = new RootCommand( "sboxbuild - Build and deployment tool for s&box\n\nRun this from your sbox project root." );

		// Compound commands (handle multiple related steps with flags)
		AddBuildCommand( rootCommand );
		AddBuildLauncherCommand( rootCommand );
		AddBuildNativeCommand( rootCommand );
		AddBootstrapCommand( rootCommand );
		AddFormatCommand( rootCommand );

		// Individual step commands
		AddBuildContentCommand( rootCommand );
		AddTestCommand( rootCommand );
		AddBuildShadersCommand( rootCommand );
		AddCheckShaderIncludesCommand( rootCommand );
		AddValveLinesCommand( rootCommand );
		AddShaderCorpusCommand( rootCommand );
		AddShaderStatsCommand( rootCommand );
		AddBorealisRenderTestsCommand( rootCommand );
		AddGenerateSolutionsCommand( rootCommand );
		AddSyncPublicRepoCommand( rootCommand );
		AddWriteVersionCommand( rootCommand );
		AddNvPatchCommand( rootCommand );
		AddSignBinariesCommand( rootCommand );
		AddBuildAddonsCommand( rootCommand );
		AddBuildMountCommand( rootCommand );
		AddUploadSymbolsCommand( rootCommand );
		AddUploadDocsCommand( rootCommand );
		AddSentryReleaseCommand( rootCommand );
		AddUploadSteamCommand( rootCommand );
		AddDiscordPostCommand( rootCommand );
		AddDownloadPublicArtifactsCommand( rootCommand );
		AddInstallGitHooksCommand( rootCommand );
		AddDownloadThirdPartyCommand( rootCommand );
		AddUploadBuildArtifactsCommand( rootCommand );
		AddPullRequestNativeCommand( rootCommand );
		AddPublishBuildCommand( rootCommand );
		AddSummaryCommand( rootCommand );
		AddNotifySlackCommand( rootCommand );
		AddReportBuildCommand( rootCommand );

		var timer = Stopwatch.StartNew();
		var result = rootCommand.Invoke( args );
		var exitCode = result != 0 ? result : Environment.ExitCode;

		GitHubActions.EndGroup();
		GitHubActions.RecordStep( args.FirstOrDefault(), timer.Elapsed, exitCode == 0 );
		return exitCode;
	}

	// ── Compound commands ─────────────────────────────────────────────────────

	private static void AddBuildLauncherCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build-launcher", "Publish the launcher using the already built managed engine" );
		var aotOption = new Option<bool>( "--aot", getDefaultValue: () => true, description: "Publish NativeAOT (use --aot false for a managed diagnostic build)" );
		var outputOption = new Option<string>( "--output", "Install directory (defaults to game)" );
		cmd.AddOption( aotOption );
		cmd.AddOption( outputOption );
		cmd.SetHandler( ( bool aot, string output ) => Environment.ExitCode = (int)new BuildLauncher( aot, output ).Run(), aotOption, outputOption );
		rootCommand.Add( cmd );
	}

	private static void AddBuildNativeCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build-native", "Build the native code whose source is in this checkout: all of it, or just the modules in engine/ThirdParty in a public one" );
		var configOption = new Option<BuildConfiguration>( "--config", getDefaultValue: () => BuildConfiguration.Developer );
		var cleanOption = new Option<bool>( "--clean", getDefaultValue: () => false );
		cmd.AddOption( configOption );
		cmd.AddOption( cleanOption );
		cmd.SetHandler( ( BuildConfiguration config, bool clean ) =>
		{
			// The full build restores what the private modules need. The public ones need nothing.
			var result = Build.IsPublicSourceDistribution()
				? new GenerateSolutions( config ).Run()
				: Build.Run( config, clean, skipManaged: true );
			if ( result == ExitCode.Success && Build.IsPublicSourceDistribution() )
				result = new BuildNative( config, clean ).Run();
			Environment.ExitCode = (int)result;
		}, configOption, cleanOption );
		rootCommand.Add( cmd );
	}

	private static void AddBuildCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build", "Build managed & native code" );

		var configOption = new Option<BuildConfiguration>( "--config",
			getDefaultValue: () => BuildConfiguration.Developer );
		var cleanOption = new Option<bool>( "--clean", getDefaultValue: () => false );
		var skipNativeOption = new Option<bool>( "--skip-native", getDefaultValue: () => false );
		var skipManagedOption = new Option<bool>( "--skip-managed", getDefaultValue: () => false );
		var pullRequestOption = new Option<bool>( "--pull-request", "Reuse compatible native artifacts or build Retail native binaries" );
		var prContentOption = new Option<bool>( "--pr-content", "Build seeded content and check the shader corpus for a Windows PR" );
		var nvpatchOption = new Option<bool>( "--nvpatch",
			description: "Apply NvPatch to the game executables once they're built",
			getDefaultValue: () => false );
		var writeVersionOption = new Option<bool>( "--write-version",
			description: "Stamp game/.version with this build's version first, as write-version does",
			getDefaultValue: () => false );

		cmd.AddOption( configOption );
		cmd.AddOption( cleanOption );
		cmd.AddOption( skipNativeOption );
		cmd.AddOption( skipManagedOption );
		cmd.AddOption( pullRequestOption );
		cmd.AddOption( nvpatchOption );
		cmd.AddOption( writeVersionOption );
		cmd.AddOption( prContentOption );

		cmd.SetHandler( ( BuildConfiguration config, bool clean, bool skipNative, bool skipManaged, bool nvpatch, bool writeVersion, bool pullRequest, bool prContent ) =>
		{
			if ( prContent && (!OperatingSystem.IsWindows() || skipManaged || config != BuildConfiguration.Developer) )
				throw new ArgumentException( "--pr-content requires a Windows Developer build with managed code." );

			GitHubActions.Title = skipNative == skipManaged ? "Build" : skipNative ? "Managed" : "Native";

			var result = writeVersion ? new WriteVersion().Run() : ExitCode.Success;
			if ( result == ExitCode.Success )
				result = Build.Run( config, clean, skipNative, skipManaged, pullRequest, prContent );
			if ( result == ExitCode.Success && nvpatch )
				result = new NvPatch().Run();

			Environment.ExitCode = (int)result;
		}, configOption, cleanOption, skipNativeOption, skipManagedOption, nvpatchOption, writeVersionOption, pullRequestOption, prContentOption );

		rootCommand.Add( cmd );
	}

	private static void AddBootstrapCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "bootstrap", "Set up a full or public source distribution for development" );
		var verboseOption = new Option<bool>( "--verbose", description: "Show full build output instead of only progress and final diagnostics" );
		cmd.AddOption( verboseOption );
		cmd.SetHandler( ( bool verbose ) =>
		{
			Environment.ExitCode = (int)Bootstrap.Run( verbose );
		}, verboseOption );
		rootCommand.Add( cmd );
	}

	private static void AddFormatCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "format", "Format all code" );
		var verifyOption = new Option<bool>( "--verify",
			description: "Verify compliance without changes",
			getDefaultValue: () => false );
		cmd.AddOption( verifyOption );
		cmd.SetHandler( ( bool verify ) =>
		{
			Environment.ExitCode = (int)FormatAll.Run( verify );
		}, verifyOption );
		rootCommand.Add( cmd );
	}

	// ── Individual step commands ──────────────────────────────────────────────

	private static void AddBuildContentCommand( RootCommand rootCommand )
	{
		var upload = new Command( "upload-content", "Upload the full content build to this CI run's shared storage" );
		var storage = new Argument<string>( "storage", "Shared build storage root" );
		upload.AddArgument( storage );
		upload.SetHandler( ( string folder ) =>
		{
			if ( !ulong.TryParse( Environment.GetEnvironmentVariable( "GITHUB_RUN_ID" ), out var run ) || run == 0 )
				throw new InvalidOperationException( "A GitHub Actions run ID is required." );
			ContentManifest.Upload( Path.GetFullPath( "game" ), Path.Combine( Path.GetFullPath( folder ), run.ToString() ) );
		}, storage );
		rootCommand.Add( upload );

		var cmd = new Command( "build-content", "Build game content" );
		var rootOption = new Option<string>( "--root", description: "Only build the content root at this path under game/, with whatever it reads from the others", getDefaultValue: () => null );
		var forceOption = new Option<bool>( "--force", description: "Compile everything again, current or not", getDefaultValue: () => false );
		cmd.AddOption( rootOption );
		cmd.AddOption( forceOption );
		var seed = new Option<bool>( "--seed", "Seed missing shaders from the published build" );
		cmd.AddOption( seed );
		cmd.SetHandler( ( string root, bool force, bool seedShaders ) =>
			Environment.ExitCode = (int)new BuildContent( root, force, seedShaders ).Run(), rootOption, forceOption, seed );
		rootCommand.Add( cmd );
	}

	private static void AddTestCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "test", "Run tests" );
		var noBuildOption = new Option<bool>( "--no-build",
			description: "Skip building before running tests (assumes projects are already built)",
			getDefaultValue: () => false );
		var filterOption = new Option<string>( "--filter",
			description: "dotnet test filter expression, e.g. TestCategory!=LiveBackend",
			getDefaultValue: () => null );
		var lavapipeOption = new Option<bool>( "--lavapipe",
			description: "Also run Borealis.Vulkan.Test, on Lavapipe (Mesa's CPU Vulkan driver), with a device required",
			getDefaultValue: () => false );
		var skipBorealisOption = new Option<bool>( "--skip-borealis",
			description: "Leave out Borealis's own tests (Borealis.Test, Borealis.Vulkan.Test), as CI does",
			getDefaultValue: () => false );
		cmd.AddOption( noBuildOption );
		cmd.AddOption( filterOption );
		cmd.AddOption( lavapipeOption );
		cmd.AddOption( skipBorealisOption );
		cmd.SetHandler( ( bool noBuild, string filter, bool lavapipe, bool skipBorealis ) =>
		{
			Environment.ExitCode = (int)new Test( noBuild, filter, lavapipe, skipBorealis ).Run();
		}, noBuildOption, filterOption, lavapipeOption, skipBorealisOption );
		rootCommand.Add( cmd );
	}

	private static void AddBuildShadersCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build-shaders", "Build shaders" );
		var forcedOption = new Option<bool>( "--forced",
			description: "Kept for scripts: Slang compiles are skipped only when every input is unchanged",
			getDefaultValue: () => false );
		var seedOption = new Option<bool>( "--seed",
			description: "Seed missing core shaders from published artifacts before incremental compilation",
			getDefaultValue: () => false );
		cmd.AddOption( forcedOption );
		cmd.AddOption( seedOption );
		cmd.SetHandler( ( bool _, bool seed ) =>
		{
			Environment.ExitCode = (int)new BuildContent( seed: seed, shadersOnly: true ).Run();
		}, forcedOption, seedOption );
		rootCommand.Add( cmd );
	}

	private static void AddCheckShaderIncludesCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "check-shader-includes", "Check that every shipped Slang shader's includes are in a player's install, and that none reaches Valve's headers" );
		cmd.SetHandler( () => Environment.ExitCode = (int)CheckShaderIncludes.Run() );
		rootCommand.Add( cmd );
	}

	private static void AddValveLinesCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "valve-lines", "Count the lines of files with a Valve copyright header and fail unless the total matches the checked-in baseline" );
		var updateOption = new Option<bool>( "--update", "Write the current count as the baseline" );
		cmd.AddOption( updateOption );
		cmd.SetHandler( ( bool update ) => Environment.ExitCode = (int)ValveLines.Run( update ), updateOption );
		rootCommand.Add( cmd );
	}

	private static void AddShaderCorpusCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "shader-corpus", "Compile the shader corpus (core shaders, BorealisLab surfaces, published Slang and package shaders) and fail on any that stopped compiling" );
		var corpusOption = new Option<string[]>( "--corpus",
			description: "A folder of published Slang shaders and package .shader_c files, repeatable. Default: SBOX_SHADER_CORPUS (';'-separated)",
			getDefaultValue: () => [] )
		{ AllowMultipleArgumentsPerToken = true };
		var updateOption = new Option<bool>( "--update",
			description: "Write the results as the baseline (engine/Tests/ShaderCorpus/baseline.tsv)",
			getDefaultValue: () => false );
		var pullRequestOption = new Option<bool>( "--pull-request",
			description: "On a pull request, run only when it changes the shader library or compiler",
			getDefaultValue: () => false );
		var requirePackagesOption = new Option<bool>( "--require-packages",
			description: "Fail without a package inventory: no corpus folders, no package .shader_c in them, or no package entries in the baseline. Default: SBOX_SHADER_CORPUS_REQUIRED=1",
			getDefaultValue: () => ShaderCorpus.PackagesRequired );
		cmd.AddOption( corpusOption );
		cmd.AddOption( updateOption );
		cmd.AddOption( pullRequestOption );
		cmd.AddOption( requirePackagesOption );
		var buildContent = new Option<bool>( "--build-content", "Also run build-content --seed alongside the corpus check" );
		cmd.AddOption( buildContent );
		cmd.SetHandler( ( string[] corpus, bool update, bool pullRequest, bool requirePackages, bool withContent ) =>
		{
			var check = new ShaderCorpus( corpus, update, pullRequest, requirePackages );
			Environment.ExitCode = (int)(withContent ? check.RunWithContent() : check.Run());
		}, corpusOption, updateOption, pullRequestOption, requirePackagesOption, buildContent );
		rootCommand.Add( cmd );
	}

	private static void AddBorealisRenderTestsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "borealis-render-tests", "Render Borealis's lab presets with BorealisLab on Lavapipe and check them against Borealis's approved images in engine/Tests/GoldenTruth/Borealis" );
		var presetOption = new Option<string[]>( "--preset",
			description: "Only these presets, repeatable. Default: BorealisLab's core suite",
			getDefaultValue: () => [] )
		{ AllowMultipleArgumentsPerToken = true };
		var updateOption = new Option<bool>( "--update",
			description: "Write the captures as the approved images",
			getDefaultValue: () => false );
		var pullRequestOption = new Option<bool>( "--pull-request",
			description: "On a pull request, run only with the render-tests label, or when it changes rendering (which adds the label); skip with skip-render-tests",
			getDefaultValue: () => false );
		var slackOption = new Option<bool>( "--notify-slack",
			description: "Tell Slack when they fail",
			getDefaultValue: () => false );
		cmd.AddOption( presetOption );
		cmd.AddOption( updateOption );
		cmd.AddOption( pullRequestOption );
		cmd.AddOption( slackOption );
		cmd.SetHandler( ( string[] presets, bool update, bool pullRequest, bool notifySlack ) =>
		{
			Environment.ExitCode = (int)new BorealisRenderTests( presets, update, pullRequest, notifySlack ).Run();
		}, presetOption, updateOption, pullRequestOption, slackOption );
		rootCommand.Add( cmd );
	}

	private static void AddShaderStatsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "shader-stats", "Compile every shader combo with AMD's Radeon GPU Analyzer and write register use and occupancy to docs/reference/shader-stats.md" );
		var asicOption = new Option<string[]>( "--asic",
			description: "Target to analyze, repeatable. The first one gets the detailed tables",
			getDefaultValue: () => ShaderStats.DefaultAsics )
		{ AllowMultipleArgumentsPerToken = true };
		var shaderOption = new Option<string[]>( "--shader",
			description: "Only recompile these .shader files, keeping the stats already gathered for the rest",
			getDefaultValue: () => [] )
		{ AllowMultipleArgumentsPerToken = true };
		cmd.AddOption( asicOption );
		cmd.AddOption( shaderOption );
		cmd.SetHandler( ( string[] asics, string[] shaders ) =>
		{
			Environment.ExitCode = (int)new ShaderStats( asics, shaders ).Run();
		}, asicOption, shaderOption );
		rootCommand.Add( cmd );
	}

	private static void AddGenerateSolutionsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "generate-solutions", "Generate Visual Studio solutions without building them" );
		var configOption = new Option<BuildConfiguration>( "--config",
			getDefaultValue: () => BuildConfiguration.Developer );
		var moduleOption = new Option<string>( "--module", getDefaultValue: () => null );
		var platformOption = new Option<string>( "--platform", getDefaultValue: () => null );
		cmd.AddOption( configOption );
		cmd.AddOption( moduleOption );
		cmd.AddOption( platformOption );
		cmd.SetHandler( ( BuildConfiguration config, string module, string platform ) =>
		{
			Environment.ExitCode = (int)new GenerateSolutions( config, module, platform ).Run();
		}, configOption, moduleOption, platformOption );
		rootCommand.Add( cmd );
	}

	private static void AddSyncPublicRepoCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "sync-public-repo", "Sync master branch to the public repository, or a Steam branch's commit to its public branch" );
		var dryRunOption = new Option<bool>( "--dry-run",
			getDefaultValue: () => false );
		var branchOption = new Option<string>( "--branch", getDefaultValue: () => SyncPublicRepo.MasterBranch,
			description: "Public branch to update. Another than master syncs --source to it, without tags" );
		var sourceOption = new Option<string>( "--source",
			description: "Commit or ref to sync to --branch (default HEAD); only a dry run may name one that isn't checked out" );
		var artifactsCommitOption = new Option<string>( "--artifacts-commit",
			description: "Commit the build outputs were built from, when not the source (a PR's merge commit); its native inputs must match" );
		var keepFilteredOption = new Option<bool>( "--keep-filtered", getDefaultValue: () => false,
			description: "On a dry run, keep the filtered repository for inspection" );
		cmd.AddOption( dryRunOption );
		cmd.AddOption( branchOption );
		cmd.AddOption( sourceOption );
		cmd.AddOption( artifactsCommitOption );
		cmd.AddOption( keepFilteredOption );
		cmd.SetHandler( ( bool dryRun, string branch, string source, string artifactsCommit, bool keepFiltered ) =>
		{
			Environment.ExitCode = (int)new SyncPublicRepo( dryRun, branch, source, artifactsCommit, keepFiltered ).Run();
		}, dryRunOption, branchOption, sourceOption, artifactsCommitOption, keepFilteredOption );
		rootCommand.Add( cmd );
	}

	private static void AddWriteVersionCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "write-version", "Write version information to game/.version" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new WriteVersion().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddNvPatchCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "nvpatch", "Apply NvPatch to game executables" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new NvPatch().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddSignBinariesCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "sign-binaries", "Sign game binaries using Azure Trusted Signing" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new SignBinaries().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddBuildAddonsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build-addons", "Build addons and menu" );
		var seedOnly = new Option<bool>( "--seed-only", "Only rebuild the bundled addon assemblies." );
		cmd.AddOption( seedOnly );
		cmd.SetHandler( ( bool onlySeeds ) => { Environment.ExitCode = (int)new BuildAddons().Run( onlySeeds ); }, seedOnly );
		rootCommand.Add( cmd );
	}

	private static void AddBuildMountCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "build-mount", "Compile mount addons into game/mounts/ " );
		var projectOption = new Option<string[]>( "--project",
			description: "Mount .sbproj(s) to build.",
			getDefaultValue: () => [] )
		{ AllowMultipleArgumentsPerToken = true };
		var outOption = new Option<string>( "--out",
			description: "Directory to put each mount's folder in. Defaults to game/mounts/",
			getDefaultValue: () => null );
		cmd.AddOption( projectOption );
		cmd.AddOption( outOption );
		cmd.SetHandler( ( string[] projects, string output ) =>
		{
			Environment.ExitCode = (int)new BuildMount( projects, output ).Run();
		}, projectOption, outOption );
		rootCommand.Add( cmd );
	}

	private static void AddUploadSymbolsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "upload-symbols", "Upload debug symbols" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new UploadSymbols().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddUploadDocsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "upload-docs", "Upload documentation schema" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new UploadDocumentation().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddSentryReleaseCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "sentry-release", "Create and finalize a Sentry release" );
		cmd.SetHandler( () =>
		{
			Environment.ExitCode = (int)new SentryRelease( "fcpnch", "sbox-native" ).Run();
		} );
		rootCommand.Add( cmd );
	}

	private static void AddUploadSteamCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "upload-steam", "Upload build to Steam" );
		var targetOption = new Option<BuildTarget>( "--target",
			getDefaultValue: () => BuildTarget.Staging );
		cmd.AddOption( targetOption );
		cmd.SetHandler( ( BuildTarget target ) =>
		{
			string branch = BuildTargetToSteamBranch( target );
			Environment.ExitCode = (int)new UploadSteam( branch ).Run();
		}, targetOption );
		rootCommand.Add( cmd );
	}

	private static void AddDiscordPostCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "discord-post", "Post a build notification to Discord" );
		var targetOption = new Option<BuildTarget>( "--target",
			getDefaultValue: () => BuildTarget.Staging );
		cmd.AddOption( targetOption );
		cmd.SetHandler( ( BuildTarget target ) =>
		{
			var commitMessage = Environment.GetEnvironmentVariable( "COMMIT_MESSAGE" ) ?? "Build completed";
			if ( commitMessage.TrimStart().StartsWith( '!' ) )
			{
				Log.Info( "Skipping Discord notification: commit message starts with '!'." );
				return;
			}
			var version = Utility.VersionName();
			var message = $"New build ({version}) ready for {target}:\n\n{commitMessage}";
			Environment.ExitCode = (int)new DiscordPostStep( message, "Build" ).Run();
		}, targetOption );
		rootCommand.Add( cmd );
	}

	private static void AddDownloadPublicArtifactsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "download-public-artifacts", "Download pre-built public artifacts" );
		var nativeOnlyOption = new Option<bool>( "--native-only",
			description: "Download only native binaries",
			getDefaultValue: () => false );
		var shadersOnlyOption = new Option<bool>( "--shaders-only",
			description: "Download only compiled shaders, to seed build-shaders",
			getDefaultValue: () => false );
		cmd.AddOption( nativeOnlyOption );
		cmd.AddOption( shadersOnlyOption );
		cmd.SetHandler( ( bool nativeOnly, bool shadersOnly ) =>
		{
			Environment.ExitCode = (int)new DownloadPublicArtifacts( nativeOnly, shadersOnly ).Run();
		}, nativeOnlyOption, shadersOnlyOption );
		rootCommand.Add( cmd );
	}

	private static void AddInstallGitHooksCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "install-git-hooks", "Install git hooks that restore public artifacts and bindings after pull, rebase and checkout. Public source distribution only; fails in a full source checkout" );
		cmd.SetHandler( () => { Environment.ExitCode = (int)new InstallGitHooks().Run(); } );
		rootCommand.Add( cmd );
	}

	private static void AddDownloadThirdPartyCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "download-thirdparty", "Download third party dependencies built by sbox-thirdparty" );
		var forceOption = new Option<bool>( "--force",
			description: "Re-download even if the current release is already extracted",
			getDefaultValue: () => false );
		cmd.AddOption( forceOption );
		cmd.SetHandler( ( bool force ) =>
		{
			Environment.ExitCode = (int)new DownloadThirdParty( force ).Run();
		}, forceOption );
		rootCommand.Add( cmd );
	}

	private static void AddUploadBuildArtifactsCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "upload-build-artifacts", "Package a runnable build into a zip and upload it to R2" );
		var steam = new Option<bool>( "--with-steam-staging", "Publish to Steam staging concurrently with R2" );
		cmd.AddOption( steam );
		cmd.SetHandler( ( bool withSteamStaging ) =>
		{
			Task<ExitCode> staging = null;
			if ( withSteamStaging )
			{
				GitHubActions.Title = "Upload build and Steam staging";
				staging = Task.Run( () => new UploadSteam( "staging" ).Run() );
			}

			var result = new UploadBuildArtifacts().Run();
			if ( staging is not null && staging.GetAwaiter().GetResult() != ExitCode.Success )
				result = ExitCode.Failure;
			Environment.ExitCode = (int)result;
		}, steam );
		rootCommand.Add( cmd );
	}

	private static void AddPullRequestNativeCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "pr-native", "Native binaries for a pull request: reuse the public ones when the PR doesn't touch native code, otherwise build them" );
		var configOption = new Option<BuildConfiguration>( "--config",
			getDefaultValue: () => BuildConfiguration.Developer );
		var cleanOption = new Option<bool>( "--clean", getDefaultValue: () => false );
		cmd.AddOption( configOption );
		cmd.AddOption( cleanOption );
		cmd.SetHandler( ( BuildConfiguration config, bool clean ) =>
		{
			Environment.ExitCode = (int)PullRequestNative.Run( config, clean );
		}, configOption, cleanOption );
		rootCommand.Add( cmd );
	}

	private static void AddPublishBuildCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "publish-build", "Test and publish the Windows PR build once both platforms pass" );
		var filterOption = new Option<string>( "--test-filter", "Filter for the Windows PR tests" ) { IsRequired = true };
		cmd.AddOption( filterOption );
		cmd.SetHandler( ( string filter ) =>
		{
			GitHubActions.Title = "Tests and publish build";
			var tests = new Test( noBuild: true, filter: filter, skipBorealis: true );
			var upload = new UploadBuildArtifacts();
			if ( upload.Run( useManifest: true, validate: tests.Run, requiredJob: "Linux" ) != ExitCode.Success )
			{
				Environment.ExitCode = (int)ExitCode.Failure;
				return;
			}

			// The build is already published; a backend hiccup shouldn't fail the job.
			if ( new ReportBuild().Run() != ExitCode.Success )
			{
				Log.Warning( "Couldn't report the build to the backend." );
				GitHubActions.Note( "not reported to the backend" );
			}
		}, filterOption );
		rootCommand.Add( cmd );
	}

	private static void AddSummaryCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "summary", "Write the GitHub Actions job summary from the steps run so far" );
		var jobStatusOption = new Option<string>( "--job-status",
			description: "The job's status so far (job.status), to notify Slack about failures",
			getDefaultValue: () => null );
		var slackOption = new Option<bool>( "--notify-slack",
			description: "Send a Slack notification when the job status is failure",
			getDefaultValue: () => false );
		cmd.AddOption( jobStatusOption );
		cmd.AddOption( slackOption );
		cmd.SetHandler( ( string jobStatus, bool notifySlack ) =>
		{
			GitHubActions.WriteSummary();

			if ( notifySlack && jobStatus == "failure" )
				Environment.ExitCode = (int)NotifySlack.Run();
		}, jobStatusOption, slackOption );
		rootCommand.Add( cmd );
	}

	private static void AddNotifySlackCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "notify-slack", "Send a workflow failure notification to Slack" );
		var messageOption = new Option<string>( "--message",
			description: "Optional custom message to include",
			getDefaultValue: () => null );
		cmd.AddOption( messageOption );
		cmd.SetHandler( ( string message ) =>
		{
			Environment.ExitCode = (int)NotifySlack.Run( message );
		}, messageOption );
		rootCommand.Add( cmd );
	}

	private static void AddReportBuildCommand( RootCommand rootCommand )
	{
		var cmd = new Command( "report-build", "Report this build to the backend Test Lab (idempotent by commit)" );

		var targetOption = new Option<BuildTarget>( "--target",
			description: "Channel this build targets (Staging/Release); only marks the channel's current build when pushed to Steam",
			getDefaultValue: () => BuildTarget.Staging );

		cmd.AddOption( targetOption );

		cmd.SetHandler( ( BuildTarget target ) =>
		{
			Environment.ExitCode = (int)new ReportBuild( target ).Run();
		}, targetOption );

		rootCommand.Add( cmd );
	}

}
