using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Facepunch.Constants;

namespace Facepunch.Steps;

internal partial class Test( bool noBuild = true, string filter = null, bool lavapipe = false, bool skipBorealis = false )
{
	/// <summary>
	/// Filter for pull request runs: everything except tests that talk to the live backend, so a
	/// backend hiccup can't fail an unrelated PR, and tests tagged <c>Slow</c> (full exports, second
	/// engine boots). Master builds still run the Slow tests.
	/// </summary>
	public const string PullRequestFilter = "TestCategory!=LiveBackend&TestCategory!=Slow";

	/// <param name="Name">The project under engine/Tests/. For projects elsewhere, use <paramref name="Path"/>.</param>
	/// <param name="NeedsEngine">Whether FACEPUNCH_ENGINE is set for it.</param>
	/// <param name="Shard">Label for one part of a project split across processes, or null.</param>
	/// <param name="ShardFilter">Which of the project's tests this part runs.</param>
	/// <param name="Isolated">Runs one test at a time, with tiered compilation off.</param>
	/// <param name="Path">The project or solution to test, relative to engine/, if it isn't under engine/Tests/.</param>
	/// <param name="Lavapipe">Runs on Lavapipe, Mesa's CPU Vulkan driver, with a GPU required: only with <c>test --lavapipe</c>.</param>
	/// <param name="Alone">Runs after the others have finished, with nothing else on the machine (<see cref="TimingTests"/>).</param>
	/// <param name="Sequential">Tests the projects of a solution one after another rather than at the same time.</param>
	/// <param name="Graphics">Contains opt-in drawing tests; <c>--lavapipe</c> enables them with <c>SBOX_TEST_GRAPHICS=1</c>.</param>
	/// <param name="ToolsMode">Switches the test host to tools mode after boot (<c>SBOX_TEST_TOOLS_MODE=1</c>).</param>
	private record TestProject( string Name, bool NeedsEngine, string Shard = null, string ShardFilter = null, bool Isolated = false, string Path = null, bool Lavapipe = false, bool Alone = false, bool Sequential = false, bool Graphics = false, bool ToolsMode = false )
	{
		public string DisplayName => Shard is null ? Name : $"{Name} ({Shard})";
		public string TestPath => Path ?? System.IO.Path.Combine( "Tests", Name, $"{Name}.csproj" );
	}

	/// <summary>
	/// Allocation tests (see engine/Tests/Shared/Allocations.cs) run in a process of their own, one at a
	/// time, so other tests' threads aren't allocating and collecting around them. Tiered compilation is
	/// off there, so everything is compiled once, fully optimised, rather than recompiled mid-measurement.
	/// </summary>
	private const string AllocationTests = "TestCategory=Allocations";
	private const string NotAllocationTests = "TestCategory!=Allocations";

	/// <summary>
	/// Tests that time how soon a thread wakes (<c>[TestCategory( "Timing" )]</c>) run once the other processes have finished:
	/// with them all running, a thread that yields can wait out whole scheduler slices, which says nothing about the code.
	/// </summary>
	private const string TimingTests = "TestCategory=Timing";
	private const string NotTimingTests = "TestCategory!=Timing";

	/// <summary>
	/// Editor GUID resolution runs in a separate headless host that enables tools mode after boot.
	/// </summary>
	private const string ToolsModeTests = "TestCategory=ToolsMode";
	private const string NotToolsModeTests = "TestCategory!=ToolsMode";

	/// <summary>
	/// Each Integration host boots an engine and runs serially. Keep the script-heavy projects
	/// together and run resource tests alongside the exports. Derive the remainder from both
	/// lists so new namespaces still run. Allocation tests always have their own host.
	/// </summary>
	private static readonly string[] IntegrationScripts = ["ScriptingTests.", "ProjectTests.", "PackageTests."];
	private static readonly string[] IntegrationContent =
	[
		"ResourceTests.", "FilesystemTests.", "MountingTests.", "NavigationTests.",
		"ShaderGraphTests.", "ActionGraphTests.", "AddonTests.BuiltInTest.", "StandaloneTests.",
		"EngineTests.ShaderUpgradeCompileTests.", "EngineTests.MaterialSheetSchemaTests.", "EngineTests.MaterialEditorDescriptionTests."
	];

	private static string IntegrationFilter( string[] include = null )
	{
		if ( include is null )
			return string.Join( '&', IntegrationScripts.Concat( IntegrationContent ).Select( x => $"FullyQualifiedName!~{x}" ).Append( NotAllocationTests ).Append( NotToolsModeTests ) );

		return $"({string.Join( '|', include.Select( x => $"FullyQualifiedName~{x}" ) )})&{NotAllocationTests}&{NotToolsModeTests}";
	}

	/// <summary>
	/// Borealis.Vulkan.Test on Lavapipe, split so no part takes much longer than the others: the GPU-driven tests (they share
	/// the renderer's globals, so they run one at a time: about six minutes on Lavapipe), then the rest by the first letter of
	/// their class's name. Every class starts with a capital, so the parts cover the project.
	/// </summary>
	private const string GpuDrivenTests = "FullyQualifiedName~BorealisVulkanTests.GpuDrivenTests.";
	private static readonly string GpuTestsAToL = GpuTestsStartingWith( "ABCDEFGHIJKL" );
	private static readonly string GpuTestsMToZ = GpuTestsStartingWith( "MNOPQRSTUVWXYZ" );
	private static string GpuTestsStartingWith( string letters ) =>
		$"({string.Join( '|', letters.Select( x => $"FullyQualifiedName~BorealisVulkanTests.{x}" ) )})&FullyQualifiedName!~BorealisVulkanTests.GpuDrivenTests.";

	/// <summary>
	/// The projects run together, followed by the tests that run alone.
	/// Sandbox.Test.Unit, Sandbox.Test.AssetCompiler, Sandbox.Test.Text, Sandbox.Test.Navigation, Sandbox.Desktop.Test and Borealis.Test run with
	/// FACEPUNCH_ENGINE removed from their environment: those tiers must work without a built native engine, so a test
	/// that sneaks in a native dependency fails here rather than on someone's bare checkout. Borealis.Test references
	/// nothing of the engine at all, so Borealis needing an engine type again fails its build.
	/// New test projects under engine/Tests/ need to be added to this list.
	/// </summary>
	private static readonly TestProject[] Projects =
	[
		new( "Sandbox.Test.Integration", NeedsEngine: true, Shard: "other", ShardFilter: IntegrationFilter() ),
		new( "Sandbox.Test.Integration", NeedsEngine: true, Shard: "scripts and projects", ShardFilter: IntegrationFilter( IntegrationScripts ) ),
		new( "Sandbox.Test.Integration", NeedsEngine: true, Shard: "resources and exports", ShardFilter: IntegrationFilter( IntegrationContent ) ),
		new( "Sandbox.Test.Integration", NeedsEngine: true, Shard: "tools mode", ShardFilter: $"{ToolsModeTests}&{NotAllocationTests}", ToolsMode: true ),
		new( "Sandbox.Test.Integration", NeedsEngine: true, Shard: "allocations", ShardFilter: AllocationTests, Isolated: true ),
		new( "Sandbox.Test.Unit", NeedsEngine: false, ShardFilter: NotAllocationTests ),
		new( "Sandbox.Test.Unit", NeedsEngine: false, Shard: "allocations", ShardFilter: AllocationTests, Isolated: true ),
		new( "Sandbox.Test.Engine", NeedsEngine: true, ShardFilter: NotAllocationTests ),
		new( "Sandbox.Test.Engine", NeedsEngine: true, Shard: "allocations", ShardFilter: AllocationTests, Isolated: true ),
		new( "Sandbox.Test.AssetCompiler", NeedsEngine: false ),
		new( "Sandbox.Test.Text", NeedsEngine: false ),
		new( "Sandbox.Test.Navigation", NeedsEngine: false ),
		new( "Sandbox.Desktop.Test", NeedsEngine: false, Graphics: true ),
		new( "Borealis.Test", NeedsEngine: false, ShardFilter: $"{NotAllocationTests}&{NotTimingTests}" ),
		new( "Borealis.Test", NeedsEngine: false, Shard: "allocations", ShardFilter: AllocationTests, Isolated: true ),
		new( "Borealis.Test", NeedsEngine: false, Shard: "timing", ShardFilter: TimingTests, Isolated: true, Alone: true ),
		new( "Sandbox.Test.NetSim", NeedsEngine: true ),
		// Two addon test hosts booting and shutting down the engine at once crash one of them at shutdown
		new( "Addons", NeedsEngine: true, Path: AddonSolution, Sequential: true ),

		new( "Borealis.Vulkan.Test", NeedsEngine: false, Shard: "gpu-driven", ShardFilter: $"{GpuDrivenTests}&{NotAllocationTests}", Lavapipe: true ),
		new( "Borealis.Vulkan.Test", NeedsEngine: false, Shard: "A-L", ShardFilter: $"{GpuTestsAToL}&{NotAllocationTests}", Lavapipe: true ),
		new( "Borealis.Vulkan.Test", NeedsEngine: false, Shard: "M-Z", ShardFilter: $"{GpuTestsMToZ}&{NotAllocationTests}", Lavapipe: true ),
		new( "Borealis.Vulkan.Test", NeedsEngine: false, Shard: "allocations", ShardFilter: AllocationTests, Isolated: true, Lavapipe: true ),
	];

	private const string AddonSolution = "../game/s&box.slnx";

	/// <summary>
	/// How many of the slowest tests to list after each project, so slow tests get noticed.
	/// </summary>
	private const int SlowestTestCount = 10;

	private record TestResult( TestProject Project, bool Success, TimeSpan Duration, List<string> Output, List<string> FailedTests, List<(string Name, double Ms)> Timings, List<(string Name, string Reason)> Inconclusive, List<string> Crashes, bool HostCrashed );

	/// <summary>How many of a project's inconclusive reasons to list after it, most common first.</summary>
	private const int InconclusiveReasonCount = 10;

	internal ExitCode Run()
	{
		try
		{
			string rootDir = Directory.GetCurrentDirectory();
			string engineDir = Path.Combine( rootDir, "engine" );
			string gameDir = Path.Combine( rootDir, "game" );

			// The tests run on the runtime the game does, not on the one running dotnet test
			if ( DownloadThirdParty.RestoreRuntime() != ExitCode.Success )
				return ExitCode.Failure;

			if ( !File.Exists( DotnetHost( gameDir ) ) )
			{
				Log.Error( $"No .NET runtime at {DotnetHost( gameDir )}: there's no {RemoteDeps.DotnetRuntime.Name} release for {NativePlatform.Current.DirectoryName}." );
				return ExitCode.Failure;
			}

			var chosen = Projects.Where( x => (lavapipe || !x.Lavapipe) && !(skipBorealis && x.Name.StartsWith( "Borealis.", StringComparison.Ordinal )) ).ToArray();
			var projects = chosen.Where( x => x.Path is null || Path.Exists( Path.Combine( engineDir, x.Path ) ) ).ToArray();

			foreach ( var project in chosen.Except( projects ) )
			{
				Log.Info( $"Skipping {project.DisplayName}: {project.Path} doesn't exist, run build-addons first." );
			}

			string icd = null;
			if ( lavapipe && (icd = LavapipeIcd( rootDir )) is null ) return ExitCode.Failure;

			// Shards share their project's outputs, and different projects share references. Build before starting
			// any test hosts: concurrent dotnet test builds race over reference assemblies, deps files and loaded DLLs.
			if ( !noBuild )
			{
				foreach ( var path in projects.Select( x => x.TestPath ).Distinct() )
				{
					if ( !Utility.RunDotnetCommand( engineDir, $"build \"{path}\" -c Release" ) )
						return ExitCode.Failure;
				}
			}

			var together = projects.Where( x => !x.Alone ).ToArray();
			Log.Info( $"Running {together.Length} test processes at the same time{(lavapipe ? $", GPU tests on Lavapipe ({icd})" : "")}, then {projects.Length - together.Length} alone..." );

			// Each run's own crash reports only, and how much memory the tests take together (TestMemory)
			if ( Directory.Exists( CrashFolder( engineDir ) ) ) Directory.Delete( CrashFolder( engineDir ), true );
			Directory.CreateDirectory( CrashFolder( engineDir ) );
			using var memory = TestMemory.Start();

			var tasks = together
				.Select( project => Task.Factory.StartNew( () => RunTestProject( project, engineDir, gameDir, icd ), TaskCreationOptions.LongRunning ) )
				.ToArray();

			// Print each project's output as one block when it finishes, rather than interleaving them.
			var results = new List<TestResult>();
			var pending = tasks.ToList();
			while ( pending.Count > 0 )
			{
				var index = Task.WaitAny( pending.ToArray() );
				var result = pending[index].Result;
				pending.RemoveAt( index );
				results.Add( result );
				PrintResult( result, memory );
			}

			foreach ( var project in projects.Where( x => x.Alone ) )
			{
				var result = RunTestProject( project, engineDir, gameDir, icd );
				results.Add( result );
				PrintResult( result, memory );
			}

			Log.Info( "" );
			Log.Info( "Test summary:" );
			if ( memory.Describe() is { } usage ) Log.Info( $"  {usage}" );
			foreach ( var result in results.OrderBy( x => Array.IndexOf( Projects, x.Project ) ) )
			{
				Log.Info( $"  {result.Project.DisplayName}: {(result.Success ? "passed" : "FAILED")} in {result.Duration.TotalSeconds:F0}s{memory.PeakOf( result.Project )}" );
			}

			var failed = results.Where( x => !x.Success ).ToList();
			foreach ( var result in failed )
			{
				Log.Error( $"{result.Project.DisplayName} tests failed!" );
			}

			if ( failed.Count > 0 )
				return ExitCode.Failure;

			Log.Info( "All tests completed successfully!" );
			return ExitCode.Success;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Test operations failed with error: {ex}" );
			return ExitCode.Failure;
		}
	}

	/// <summary>The dotnet of the runtime in game/bin/dotnet, which the test hosts run on.</summary>
	private static string DotnetHost( string gameDir ) => Path.Combine( gameDir, "bin", "dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet" );

	/// <summary>
	/// Runs a single test project with the environment its tier expects, collecting its output and
	/// the duration of every test.
	/// </summary>
	private TestResult RunTestProject( TestProject project, string engineDir, string gameDir, string lavapipeIcd )
	{
		// The build phase above, or the caller's build, has finished before any hosts start.
		var filters = new[] { filter, project.ShardFilter }.Where( x => !string.IsNullOrEmpty( x ) ).Select( x => $"({x})" ).ToArray();
		var filterFlag = filters.Length == 0 ? string.Empty : $" --filter \"{string.Join( "&", filters )}\"";
		// MSBuild otherwise tests a solution's projects in parallel
		var sequentialFlag = project.Sequential ? " -m:1" : string.Empty;
		// Run settings after the --. The test host runs on game/bin/dotnet's dotnet rather than the one running this:
		// given a host path, vstest starts testhost.dll with it on every platform, never testhost.exe. An isolated
		// project also overrides the assembly's [Parallelize] and turns tiered compilation off in the test host only
		var isolatedSettings = project.Isolated ? " MSTest.Parallelize.Workers=1 RunConfiguration.EnvironmentVariables.DOTNET_TieredCompilation=0" : string.Empty;
		var runSettings = $" -- \"RunConfiguration.DotNetHostPath={DotnetHost( gameDir )}\"{isolatedSettings}";

		// A hung test ends its process and gets named, rather than running into the job's time limit
		const string hangFlag = " --blame-hang-timeout 15m --blame-hang-dump-type none";

		// A results file too: the console counts inconclusive tests as skipped, and only the results say which they were
		var trx = Path.Combine( engineDir, "TestResults", "sboxbuild", $"{Regex.Replace( project.DisplayName, "[^A-Za-z0-9.]+", "-" ).Trim( '-' )}.trx" );
		if ( File.Exists( trx ) ) File.Delete( trx );
		var testArgs = $"test \"{project.TestPath}\" --logger \"console;verbosity=normal;consoleLoggerParameters=ErrorsOnly\" --logger \"trx;LogFileName={trx}\" -c Release --no-build{sequentialFlag}{filterFlag}{hangFlag}{runSettings}";

		var output = new List<string>();
		var failedTests = new List<string>();
		var timings = new List<(string, double)>();
		StringBuilder currentFailedTestInfo = new();
		var isCollectingFailedTestInfo = false;

		var environment = new Dictionary<string, string>
		{
			{ "FACEPUNCH_ENGINE", project.NeedsEngine ? gameDir : null },
			{ "DOTNET_TieredCompilation", null },
			{ TestMemory.Tag, project.DisplayName },
			{ "SBOX_TEST_TOOLS_MODE", project.ToolsMode ? "1" : null },
		};

		// Lavapipe alone, with no implicit layers (vendor switchable graphics, overlays) between it and the tests.
		// Borealis.Vulkan.Test requires a device and validation layer; desktop drawing opts into its GPU tests.
		// Optional Borealis content fixtures (glass, foliage, the rail) can still be inconclusive.
		if ( project.Lavapipe || (project.Graphics && lavapipeIcd is not null) )
		{
			environment["VK_DRIVER_FILES"] = lavapipeIcd;
			environment["VK_LOADER_LAYERS_DISABLE"] = "~implicit~";
			environment["SBOX_TEST_REQUIRE"] = "gpu";
			if ( project.Graphics ) environment["SBOX_TEST_GRAPHICS"] = "1";

			// glibc gives each thread that allocates its own heap arena and keeps what's freed in it. Lavapipe's and the shader
			// compiler's many threads grew one M-Z host to 7.2 GB that way (2.9 GB with two arenas, and faster), and with the
			// other test processes running alongside, the OOM killer ended a Lavapipe host mid-run in CI
			if ( OperatingSystem.IsLinux() ) environment["MALLOC_ARENA_MAX"] = "2";
		}

		// Steam's game server finds steamclient.so through the loader's path (or ~/.steam/sdk64), which is read once at
		// process start, so the test host needs the engine's native folder on it from the beginning
		if ( project.NeedsEngine && OperatingSystem.IsLinux() )
		{
			var native = Path.Combine( gameDir, "bin", System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linuxsteamrtarm64" : "linuxsteamrt64" );
			var existing = Environment.GetEnvironmentVariable( "LD_LIBRARY_PATH" );
			environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty( existing ) ? native : $"{native}:{existing}";
		}

		// A test host that crashes writes .NET's crash report (every thread's native and managed frames, no dump), which
		// PrintResult shows, so a crash in native code says where it was rather than only that the host went away
		var crashName = $"{Regex.Replace( project.DisplayName, "[^A-Za-z0-9.]+", "-" ).Trim( '-' )}.";
		if ( OperatingSystem.IsLinux() )
		{
			environment["DOTNET_DbgEnableMiniDump"] = "1";
			environment["DOTNET_EnableCrashReportOnly"] = "1";
			environment["DOTNET_DbgMiniDumpName"] = Path.Combine( CrashFolder( engineDir ), $"{crashName}%p" );
		}

		// vstest says a test host crashed on its standard error, which isn't collected with the output
		var hostCrashed = false;
		var timer = Stopwatch.StartNew();
		bool success = Utility.RunProcess(
			"dotnet",
			testArgs,
			engineDir,
			environment,
			onDataReceived: ( sender, e ) =>
			{
				if ( e.Data == null )
					return;

				lock ( output )
				{
					output.Add( e.Data );

					var timing = TestDuration().Match( e.Data );
					if ( timing.Success )
					{
						timings.Add( (timing.Groups["name"].Value, ParseDuration( timing.Groups["duration"].Value )) );
					}

					// A bit hacky but we collect failed tests to get a nicer summary in the end
					if ( isCollectingFailedTestInfo && e.Data.TrimStart().StartsWith( "Passed" ) )
					{
						failedTests.Add( currentFailedTestInfo.ToString().Trim( '\n' ) );
						currentFailedTestInfo.Clear();
						isCollectingFailedTestInfo = false;
					}
					if ( e.Data.TrimStart().StartsWith( "Failed " ) )
					{
						isCollectingFailedTestInfo = true;
					}
					if ( isCollectingFailedTestInfo )
					{
						currentFailedTestInfo.AppendLine( e.Data );
					}
				}
			},
			onErrorReceived: ( sender, e ) =>
			{
				if ( e.Data?.Contains( "Test host process crashed", StringComparison.Ordinal ) == true ) Volatile.Write( ref hostCrashed, true );
			}
		);

		lock ( output )
		{
			if ( isCollectingFailedTestInfo )
			{
				failedTests.Add( currentFailedTestInfo.ToString().Trim( '\n' ) );
			}

			var crashes = Directory.Exists( CrashFolder( engineDir ) ) ? Directory.GetFiles( CrashFolder( engineDir ), $"{crashName}*.crashreport.json" ).Order().ToList() : [];
			return new TestResult( project, success, timer.Elapsed, output, failedTests, timings, ReadInconclusive( trx ), crashes, Volatile.Read( ref hostCrashed ) );
		}
	}

	private static void PrintResult( TestResult result, TestMemory memory )
	{
		var project = result.Project;
		RecordForSummary( result );

		GitHubActions.Group( $"{project.DisplayName} ({(result.Success ? "passed" : "failed")}, {result.Duration.TotalSeconds:F0}s)" );
		Log.Info( "" );
		Log.Info( project.NeedsEngine
			? $"===== {project.DisplayName} ({result.Duration.TotalSeconds:F0}s) ====="
			: $"===== {project.DisplayName} ({result.Duration.TotalSeconds:F0}s, FACEPUNCH_ENGINE removed - this tier must not need the native engine) =====" );

		foreach ( var line in result.Output )
		{
			Log.Info( line );
		}

		if ( result.Timings.Count > 0 )
		{
			Log.Info( "" );
			Log.Info( $"Slowest tests ({project.DisplayName}):" );
			foreach ( var (name, ms) in result.Timings.OrderByDescending( x => x.Ms ).Take( SlowestTestCount ) )
			{
				Log.Info( $"  {ms / 1000.0,7:F2}s  {name}" );
			}
		}

		// Failures stay outside the collapsed output so they're readable straight away.
		GitHubActions.EndGroup();

		// The run says only that the host crashed: without a report, .NET never saw it (the OOM killer, see the summary's memory line)
		if ( !result.Success && result.Crashes.Count == 0 && OperatingSystem.IsLinux() && result.HostCrashed )
		{
			Log.Info( "" );
			Log.Info( memory.AnyKilled
				? $"A test host of {project.DisplayName} ended without a crash report, and the OOM killer has ended a process since the tests started: out of memory, not a crash in the test that was running. The test summary says how much memory each test process held."
				: $"A test host of {project.DisplayName} ended without a crash report: killed rather than crashed." );
		}

		foreach ( var report in result.Crashes )
		{
			Log.Info( "" );
			Log.Info( $"Crash report ({project.DisplayName}): {report}" );
			foreach ( var line in CrashReport.Describe( report ) ) Log.Info( $"  {line}" );
		}

		if ( result.Inconclusive.Count > 0 )
		{
			Log.Info( "" );
			Log.Info( $"Inconclusive ({project.DisplayName}): {result.Inconclusive.Count}, by reason:" );
			foreach ( var reason in result.Inconclusive.GroupBy( x => x.Reason ).OrderByDescending( x => x.Count() ).Take( InconclusiveReasonCount ) )
			{
				Log.Info( $"  {reason.Count(),5}  {reason.Key} (e.g. {reason.First().Name})" );
			}
		}

		if ( !result.Success )
		{
			Log.Info( "" );
			Log.Info( $"Failed Tests Summary ({project.DisplayName}):" );
			Log.Info( "" );

			foreach ( var failedTest in result.FailedTests )
			{
				Log.Info( failedTest );
				Log.Info( "" );
			}
		}
	}

	/// <summary>
	/// Hands the counts from dotnet test's closing totals, and each failure's message and location,
	/// to the job summary.
	/// </summary>
	private static void RecordForSummary( TestResult result )
	{
		int Count( Regex pattern ) => result.Output
			.Select( line => pattern.Match( line ) )
			.Where( match => match.Success )
			.Sum( match => int.Parse( match.Groups["count"].Value, CultureInfo.InvariantCulture ) );

		var name = result.Project.Name.Replace( "Sandbox.Test.", "" );
		GitHubActions.AddTests( new( name, Count( PassedCount() ), Count( FailedCount() ), Count( SkippedCount() ), result.Inconclusive.Count ) );

		// A collected block runs until the next passing test, so back-to-back failures share one.
		var blocks = new List<string>();
		foreach ( var line in result.FailedTests.SelectMany( x => x.Split( '\n' ) ) )
		{
			if ( FailedName().IsMatch( line ) || blocks.Count == 0 ) blocks.Add( "" );
			blocks[^1] += line + "\n";
		}

		foreach ( var failure in blocks )
		{
			var lines = failure.Split( '\n' ).Select( x => x.Trim() ).ToList();
			var method = StackMethod().Match( failure );
			var location = StackLocation().Match( failure );
			var test = method.Success
				? string.Join( '.', method.Groups["method"].Value.Split( '.' ).TakeLast( 2 ) )
				: FailedName().Match( failure ) is { Success: true } header ? header.Groups["name"].Value : lines.FirstOrDefault() ?? "";

			var message = lines
				.SkipWhile( x => x != "Error Message:" ).Skip( 1 )
				.TakeWhile( x => x != "Stack Trace:" && x.Length > 0 );

			var text = string.Join( ' ', message );
			var file = location.Success ? location.Groups["file"].Value : null;
			var line = location.Success ? location.Groups["line"].Value : null;

			GitHubActions.AddFailure( new( test, text, file is null ? null : $"{Path.GetFileName( file )}:{line}" ) );
			GitHubActions.Error( $"Test failed: {test}", text.Length > 0 ? text : "See the Tests log.",
				file is null ? null : Path.GetRelativePath( Directory.GetCurrentDirectory(), file ), line );
		}
	}

	/// <summary>
	/// The tests a results file has as inconclusive, each with the first line of its reason. The results call them not
	/// executed, as they do ignored tests; an inconclusive test threw (Assert.Inconclusive, in its body or its initialisation)
	/// and has a stack trace, an ignored one never ran and has none. Empty when there's no file.
	/// </summary>
	private static List<(string Name, string Reason)> ReadInconclusive( string trx )
	{
		var found = new List<(string, string)>();
		if ( !File.Exists( trx ) ) return found;

		try
		{
			XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
			foreach ( var result in XDocument.Load( trx ).Descendants( ns + "UnitTestResult" ) )
			{
				if ( (string)result.Attribute( "outcome" ) != "NotExecuted" ) continue;
				var error = result.Element( ns + "Output" )?.Element( ns + "ErrorInfo" );
				if ( string.IsNullOrWhiteSpace( (string)error?.Element( ns + "StackTrace" ) ) ) continue;

				var message = ((string)error.Element( ns + "Message" ) ?? "").Split( '\n' )[0].Trim();
				message = message.Replace( "Assert.Inconclusive failed. ", "" );
				var threw = message.IndexOf( " threw exception. ", StringComparison.Ordinal );
				if ( threw >= 0 ) message = message[(threw + " threw exception. ".Length)..];
				found.Add( ((string)result.Attribute( "testName" ) ?? "", message.Length > 160 ? message[..160] + "..." : message) );
			}
		}
		catch ( Exception e ) when ( e is System.Xml.XmlException or IOException )
		{
			Log.Warning( $"Couldn't read {trx}: {e.Message}" );
		}

		return found;
	}

	/// <summary>
	/// Lavapipe's ICD manifest: LAVAPIPE_ICD, else on Linux the distribution's (mesa-vulkan-drivers), else on Windows the
	/// pinned release the render tests use. Null, having said why, when there's none.
	/// </summary>
	private static string LavapipeIcd( string root )
	{
		if ( OperatingSystem.IsWindows() || !string.IsNullOrEmpty( Environment.GetEnvironmentVariable( "LAVAPIPE_ICD" ) ) )
			return BorealisRenderTests.FindLavapipe( root );

		string[] candidates = ["/usr/share/vulkan/icd.d/lvp_icd.json", "/usr/share/vulkan/icd.d/lvp_icd.x86_64.json", "/usr/share/vulkan/icd.d/lvp_icd.aarch64.json"];
		var found = candidates.FirstOrDefault( File.Exists );
		if ( found is null ) Log.Error( "Lavapipe isn't installed: install mesa-vulkan-drivers, or set LAVAPIPE_ICD to an lvp_icd.json" );
		return found;
	}

	/// <summary>
	/// Parses a console logger duration such as "< 1 ms", "250 ms", "3 s" or "1 m 2 s" into milliseconds.
	/// </summary>
	private static double ParseDuration( string text )
	{
		if ( text.TrimStart().StartsWith( '<' ) )
			return 0;

		double total = 0;
		foreach ( Match part in DurationPart().Matches( text ) )
		{
			var value = double.Parse( part.Groups["value"].Value, CultureInfo.InvariantCulture );
			total += part.Groups["unit"].Value switch
			{
				"ms" => value,
				"s" => value * 1000,
				"m" => value * 60_000,
				"h" => value * 3_600_000,
				_ => 0,
			};
		}
		return total;
	}

	[GeneratedRegex( @"^\s+(?:Passed|Failed) (?<name>.+?) \[(?<duration>[^\]]+)\]\s*$" )]
	private static partial Regex TestDuration();

	[GeneratedRegex( @"(?<value>[\d.]+)\s*(?<unit>ms|s|m|h)\b" )]
	private static partial Regex DurationPart();

	[GeneratedRegex( @"^\s*Passed:\s*(?<count>\d+)\s*$" )]
	private static partial Regex PassedCount();

	[GeneratedRegex( @"^\s*Failed:\s*(?<count>\d+)\s*$" )]
	private static partial Regex FailedCount();

	[GeneratedRegex( @"^\s*Skipped:\s*(?<count>\d+)\s*$" )]
	private static partial Regex SkippedCount();

	[GeneratedRegex( @"^\s*Failed (?<name>.+?) \[" )]
	private static partial Regex FailedName();

	[GeneratedRegex( @"\bat (?<method>[\w.`<>]+)\(" )]
	private static partial Regex StackMethod();

	[GeneratedRegex( @" in (?<file>.+?):line (?<line>\d+)" )]
	private static partial Regex StackLocation();
}
