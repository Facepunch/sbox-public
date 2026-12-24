using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using Borealis.Slang.Native;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// The threads Slang compiles on (<see cref="SlangWorkers"/>): after a burst of work they end once they've waited
/// <see cref="SlangWorkers.IdleTimeout"/> for more, down to one, each destroying an idle session as it goes, so a game's
/// compiles don't keep a session's memory per thread for good. The next burst makes them again.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SlangWorkerTests
{
	[TestMethod]
	[DataRow( 1, 4096, 1 )]
	[DataRow( 16, -1024, 1 )]
	[DataRow( 16, 767, 1 )]
	[DataRow( 16, 768, 2 )]
	[DataRow( 16, 4096, 10 )]
	[DataRow( 32, 16384, 31 )]
	public void EditorLimitsWorkersByCpuAndMemoryAfterReserve( int processors, int mib, int expected )
	{
		Assert.AreEqual( expected, SlangWorkers.EditorLimit( processors, (long)mib << 20 ) );
	}

	[TestMethod]
	public void EditorResizesWithQueuedJobsAndRetiresSurplusSessions()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var max = SlangCompiler.CompileThreads;
		var previous = SlangWorkers.EditorMemoryBudget;
		long budget = 0;
		using var resume = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var jobs = new List<Task<int>>();
		try
		{
			SlangCompiler.CompileThreads = 4;
			SlangWorkers.EditorMemoryBudget = () => Interlocked.Read( ref budget );
			jobs.Add( SlangWorkers.Run( () => resume.Wait( TimeSpan.FromSeconds( 60 ) ) ? 1 : 0, null ) );
			Assert.IsTrue( Wait( () => SlangWorkers.Running == 1 ) );
			for ( int i = 0; i < 3; i++ )
			{
				jobs.Add( SlangWorkers.Run( () =>
				{
					var session = SlangApi.Rent( native );
					try { return release.Wait( TimeSpan.FromSeconds( 60 ) ) ? 1 : 0; }
					finally { SlangApi.Return( session ); }
				}, null ) );
			}

			Assert.AreEqual( 1, SlangWorkers.Running );
			// No more submissions. Already queued jobs must use newly available capacity.
			Interlocked.Exchange( ref budget, 3 * SlangWorkers.BytesPerWorker );
			resume.Set();
			Assert.IsTrue( Wait( () => SlangApi.InUse == 3 ), Left() );
			Interlocked.Exchange( ref budget, 0 );
			Assert.AreEqual( 1, SlangWorkers.WorkerLimit );
			Assert.AreEqual( 3, SlangApi.InUse );
			// The backlog must resume after surplus workers release their native memory.
			jobs.Add( SlangWorkers.Run( () => SlangApi.Sessions, null ) );
			release.Set();
			Assert.IsTrue( Task.WaitAll( jobs.ToArray(), TimeSpan.FromSeconds( 60 ) ), Left() );
			Assert.AreEqual( 1, SlangWorkers.Threads );
			Assert.AreEqual( 1, SlangApi.Sessions );
			Assert.IsTrue( jobs.All( job => job.Result == 1 ) );
		}
		finally
		{
			resume.Set();
			release.Set();
			SlangWorkers.EditorMemoryBudget = previous;
			SlangCompiler.CompileThreads = max;
			Task.WaitAll( jobs.ToArray(), TimeSpan.FromSeconds( 60 ) );
		}
	}

	[TestMethod]
	[DataRow( 1, 1 )]
	[DataRow( 2, 2 )]
	[DataRow( 8, 2 )]
	public void GameClientBoundsSessionsAndReleasesTheLastOne( int available, int expected )
	{
		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangCompiler.CompileThreads;
		var warm = SlangCompiler.KeepCompilerWarm;
		try
		{
			SlangCompiler.CompileThreads = available;
			SlangCompiler.ConfigureGameClient();
			Assert.AreEqual( expected, SlangCompiler.CompileThreads );
			Assert.IsFalse( SlangCompiler.KeepCompilerWarm );
			Assert.AreEqual( TimeSpan.FromMilliseconds( 750 ), SlangWorkers.IdleTimeout );
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangCompiler.CompileThreads = max;
			SlangCompiler.KeepCompilerWarm = warm;
		}
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void IdleCompileThreadsEndWithTheirSessions( bool keepWarm )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangApi.MaxSessions;
		var wasWarm = SlangCompiler.KeepCompilerWarm;
		var kept = keepWarm ? 1 : 0;
		try
		{
			SlangCompiler.KeepCompilerWarm = keepWarm;
			SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 300 );
			SlangApi.MaxSessions = Math.Max( max, 3 );

			// A burst: jobs that each hold a session at once, so three threads and three sessions are made
			int Burst()
			{
				using var together = new Barrier( 3 );
				var clock = System.Diagnostics.Stopwatch.StartNew();
				var jobs = Enumerable.Range( 0, 3 ).Select( _ => SlangWorkers.Run( () =>
				{
					var session = SlangApi.Rent( native );
					together.SignalAndWait( TimeSpan.FromSeconds( 30 ) );
					SlangApi.Return( session );
					return 0;
				}, null ) ).ToArray();
				Task.WaitAll( jobs, TimeSpan.FromSeconds( 60 ) );
				Console.WriteLine( $"burst with {SlangApi.Sessions} sessions took {clock.Elapsed.TotalMilliseconds:F0} ms" );
				return Math.Max( SlangWorkers.Threads, SlangApi.Sessions );
			}

			Assert.IsTrue( Burst() >= 3, "a thread and a session per job at once" );
			Assert.IsTrue( Wait( () => SlangWorkers.Threads == kept && SlangApi.Sessions == kept ), $"down to {kept} threads and sessions once idle ({Left()})" );

			// The next burst makes them again, and works
			Assert.IsTrue( Burst() >= 3, "made again for the next burst" );
			Assert.IsTrue( Wait( () => SlangWorkers.Threads == kept && SlangApi.Sessions == kept ), $"and given back again ({Left()})" );
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangApi.MaxSessions = max;
			SlangCompiler.KeepCompilerWarm = wasWarm;
		}
	}

	/// <summary>
	/// The compile threads run below normal priority unless a host says a loading screen hides the frames
	/// (<see cref="SlangWorkers.Yield"/> off): then at normal priority, threads already running too, as the pipeline builders do.
	/// Before, they stayed below normal behind a loading screen and lost their processors to the load's own threads while the
	/// load waited for them.
	/// </summary>
	[TestMethod]
	public void CompileThreadsRunAtNormalPriorityBehindALoadingScreen()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "A thread's priority only moves on Windows" );
		static ThreadPriority JobPriority() => SlangWorkers.Run( () => Thread.CurrentThread.Priority, null ).WaitAsync( TimeSpan.FromSeconds( 30 ) ).GetAwaiter().GetResult();

		// A device another test left loading may have turned it off: as frames are watched first
		var was = SlangWorkers.Yield;
		try
		{
			SlangWorkers.Yield = true;
			Assert.AreEqual( ThreadPriority.BelowNormal, JobPriority(), "below normal while frames are watched" );
			SlangWorkers.Yield = false;
			Assert.AreEqual( ThreadPriority.Normal, JobPriority(), "normal behind a loading screen, on a thread already made" );
			SlangWorkers.Yield = true;
			Assert.AreEqual( ThreadPriority.BelowNormal, JobPriority(), "below normal again once it goes" );
		}
		finally
		{
			SlangWorkers.Yield = was;
		}
	}

	/// <summary>
	/// A compile thread takes the oldest urgent job first, then the oldest background one that leads (a map's stages as its
	/// package mounts, <see cref="CompilePriority.Leading"/>), then the oldest. Before, background jobs went in turn, and a
	/// map mounted after its game compiled its stages behind the game's until the load's end.
	/// </summary>
	[TestMethod]
	public void LeadingBackgroundJobsGoBeforeOtherBackgroundOnes()
	{
		static (Action Job, Action Cancel, CompilePriority Priority) Job( CompilePriority priority ) => (() => { }, () => { }, priority);
		var older = CompilePriority.Background();
		var leading = CompilePriority.Leading();
		var later = CompilePriority.Background();
		var jobs = new List<(Action Job, Action Cancel, CompilePriority Priority)> { Job( older ), Job( leading ), Job( later ) };
		Assert.AreEqual( 1, SlangWorkers.Next( jobs ), "the leading one before an older background one" );
		later.Urgent = true;
		Assert.AreEqual( 2, SlangWorkers.Next( jobs ), "an urgent one before both" );
		Assert.AreEqual( 0, SlangWorkers.Next( [Job( CompilePriority.Background() ), Job( CompilePriority.Background() )] ), "else the oldest" );
		Assert.AreEqual( 1, SlangWorkers.Next( [Job( leading ), Job( null )] ), "a job of no priority is urgent" );
	}

	/// <summary>
	/// Behind a loading screen (<see cref="SlangWorkers.Yield"/> off) a background job nothing waits for yet (a mount's) still
	/// runs below normal priority, so it takes no processor from what the load waits for; once something comes to wait for it
	/// (<see cref="CompilePriority.Urgent"/>) its thread is raised to normal while it runs. Before, every compile behind a
	/// loading screen ran at normal priority: a cold Flatgrass load's 34 mount stages, which no draw had asked for, took 84 s
	/// of the processors from the pipelines the load waited for.
	/// </summary>
	[TestMethod]
	public void BackgroundCompilesStayBelowNormalBehindALoadingScreenUntilWaitedFor()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "A thread's priority only moves on Windows" );
		var was = SlangWorkers.Yield;
		try
		{
			SlangWorkers.Yield = false;
			var background = CompilePriority.Background();
			Assert.AreEqual( ThreadPriority.BelowNormal, SlangWorkers.Run( () => Thread.CurrentThread.Priority, background ).WaitAsync( TimeSpan.FromSeconds( 30 ) ).GetAwaiter().GetResult(), "a background job below normal" );
			Assert.AreEqual( ThreadPriority.Normal, SlangWorkers.Run( () => Thread.CurrentThread.Priority, null ).WaitAsync( TimeSpan.FromSeconds( 30 ) ).GetAwaiter().GetResult(), "an urgent job at normal" );

			// A background job running when something comes to wait for it: raised
			using var started = new ManualResetEventSlim();
			using var raised = new ManualResetEventSlim();
			var waitedFor = CompilePriority.Background();
			var job = SlangWorkers.Run( () =>
			{
				var before = Thread.CurrentThread.Priority;
				started.Set();
				raised.Wait( TimeSpan.FromSeconds( 30 ) );
				return (before, after: Thread.CurrentThread.Priority);
			}, waitedFor );
			Assert.IsTrue( started.Wait( TimeSpan.FromSeconds( 30 ) ) );
			waitedFor.Urgent = true;
			raised.Set();
			var (before, after) = job.WaitAsync( TimeSpan.FromSeconds( 30 ) ).GetAwaiter().GetResult();
			Assert.AreEqual( ThreadPriority.BelowNormal, before, "below normal while nothing waited for it" );
			Assert.AreEqual( ThreadPriority.Normal, after, "raised once something waits for it" );
		}
		finally
		{
			SlangWorkers.Yield = was;
		}
	}

	/// <summary>
	/// Compile bursts with the threads going idle between them, so threads end and destroy sessions while the one left keeps
	/// compiling. Slang keeps the session a thread made as that thread's current one (its thread-local AST builder, which
	/// reflection reads), so a session destroyed by any other thread left its maker reflecting through freed memory: the
	/// test host crashed in <c>spReflection_ToJson</c>. Each thread now makes, keeps and destroys a session of its own.
	/// </summary>
	[TestMethod]
	public void BurstsBetweenIdleThreadsReflectThroughLiveSessions()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "passes", "frame", "morph_composite.shader" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var shaders = Path.Combine( core, "shaders" );
		var compiler = new SlangCompiler( native, [shaders] );
		var module = PassModule.Read( Path.Combine( shaders, "passes", "frame", "morph_composite.shader" ), [shaders] );
		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangApi.MaxSessions;
		try
		{
			SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 50 );
			SlangApi.MaxSessions = Math.Max( max, 4 );
			for ( int burst = 0; burst < 20; burst++ )
			{
				// Values no other compile has, so each one compiles (and reflects) rather than coming from a cache
				var jobs = Enumerable.Range( 0, 8 ).Select( i => compiler.CompilePassAsync( module, i % 2 == 0 ? StageKind.Vertex : StageKind.Pixel,
					new Dictionary<string, int> { ["D_COMPOSITETYPE"] = i / 2 % 2, ["BOREALIS_TEST_BURST"] = burst * 8 + i } ) ).ToArray();
				Assert.IsTrue( Task.WaitAll( jobs, TimeSpan.FromSeconds( 120 ) ), $"burst {burst} compiled" );
				Assert.IsTrue( Wait( () => SlangWorkers.Threads == 1 && SlangApi.Sessions == 1 ), $"burst {burst}: down to one thread and session ({Left()})" );
			}
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangApi.MaxSessions = max;
		}
	}

	/// <summary>
	/// As the process exits (<see cref="SlangWorkers.Close"/>) the compile threads start no more jobs, those queued and any asked
	/// for later are cancelled, and the running ones finish before it goes on. Outside Windows, <c>exit</c> destroys Slang's own
	/// globals while other threads keep running: a test host that exited with compiles running read Slang's capability tables
	/// freed under <c>spCompile</c> (a heap-use-after-free under ASan, a crash at exit without it).
	/// </summary>
	[TestMethod]
	public void ExitingFinishesRunningCompilesAndStartsNoMore()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "passes", "frame", "morph_composite.shader" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var shaders = Path.Combine( core, "shaders" );
		var compiler = new SlangCompiler( native, [shaders] );
		var module = PassModule.Read( Path.Combine( shaders, "passes", "frame", "morph_composite.shader" ), [shaders] );
		var max = SlangApi.MaxSessions;
		try
		{
			SlangApi.MaxSessions = Math.Max( max, 2 );
			// Values no other compile has, so each one compiles rather than coming from a cache; more than the threads take at once
			var salt = Environment.TickCount;
			var jobs = Enumerable.Range( 0, 8 * SlangApi.MaxSessions ).Select( i => compiler.CompilePassAsync( module, i % 2 == 0 ? StageKind.Vertex : StageKind.Pixel,
				new Dictionary<string, int> { ["D_COMPOSITETYPE"] = i / 2 % 2, ["BOREALIS_TEST_EXIT"] = salt + i } ) ).ToArray();
			Assert.IsTrue( Wait( () => SlangWorkers.Running > 0 ), "compiles running" );

			Assert.IsTrue( SlangWorkers.Close( TimeSpan.FromSeconds( 120 ) ), "the running compiles finished" );
			Assert.AreEqual( 0, SlangWorkers.Running, "none running once closed" );
			Assert.IsTrue( Task.WaitAll( [.. jobs.Select( j => j.ContinueWith( _ => { } ) )], TimeSpan.FromSeconds( 10 ) ), "every job compiled or was cancelled" );
			Assert.IsTrue( jobs.Any( j => j.IsCanceled ), "the queued ones were cancelled" );
			Assert.IsTrue( jobs.All( j => j.IsCanceled || j.Status == TaskStatus.RanToCompletion ), string.Join( "\n", jobs.Where( j => j.IsFaulted ).Select( j => j.Exception.InnerException.Message ).Take( 3 ) ) );

			var late = SlangWorkers.Run( () => 1, null );
			Assert.IsTrue( late.IsCanceled, "a job asked for once closed is cancelled, never run" );
		}
		finally
		{
			SlangWorkers.Reopen();
			SlangApi.MaxSessions = max;
		}

		// Open again (for the tests after this one): jobs run
		Assert.AreEqual( 1, SlangWorkers.Run( () => 1, null ).Wait( TimeSpan.FromSeconds( 30 ) ) ? 1 : 0, "jobs run again once reopened" );
	}

	/// <summary>
	/// A cold content compile's shape: many threads at once each wait for the <c>[Material]</c> layouts of the core and
	/// package surface shaders (<see cref="SlangCompiler.ReflectLayout"/>, uncached), in rounds with the compile threads going
	/// idle between them, so sessions are destroyed and made again while others reflect. Slang resolves reflected types
	/// through the AST builder of the session the calling thread made (thread-local): a session compiled or reflected on by
	/// any other thread resolves through another session's builder, or none, and the process crashed in
	/// <c>MaterialReflection.Read</c>. Rounds and threads: <c>BOREALIS_SLANG_STRESS_ROUNDS</c>, <c>_THREADS</c>.
	/// </summary>
	[TestMethod]
	public void ManyThreadsReflectMaterialsWhileSessionsAreRecycled()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "standard.shader" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var game = Path.GetDirectoryName( core );
		var native = EngineFolders.NativeIn( game );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var coreShaders = Path.Combine( core, "shaders" );
		var addons = Path.Combine( game, "addons" );
		var files = Directory.EnumerateFiles( coreShaders, "*.shader" )
			.Concat( Directory.Exists( addons ) ? Directory.EnumerateFiles( addons, "*.shader", SearchOption.AllDirectories ) : [] )
			.Where( ShaderFormat.IsSlangSourceFile )
			.Select( f => (Path: f, Declaration: ShaderDeclaration.Parse( File.ReadAllText( f ) )) )
			.Where( f => f.Declaration.Material is not null && f.Declaration.Kind is ShaderModuleKind.Surface or ShaderModuleKind.Raw )
			.Select( f => (f.Path, f.Declaration, Compiler: new SlangCompiler( native, [.. new[] { Path.GetDirectoryName( f.Path ), coreShaders }.Distinct()] )) )
			.ToArray();
		if ( files.Length < 4 ) Missing.Content( $"Only {files.Length} surface shaders with a [Material] struct" );

		// Each shader's layout as one thread first reflects it: every later reflection has the same fields
		var expected = files.ToDictionary( f => f.Path, f => Fields( f.Compiler.ReflectLayout( f.Path, f.Declaration ) ) );

		var rounds = int.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_SLANG_STRESS_ROUNDS" ), out var r ) ? r : 6;
		var callers = int.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_SLANG_STRESS_THREADS" ), out var t ) ? t : 24;
		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangApi.MaxSessions;
		try
		{
			SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 20 );
			SlangApi.MaxSessions = 8;
			for ( int round = 0; round < rounds; round++ )
			{
				var clock = System.Diagnostics.Stopwatch.StartNew();
				var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
				var threads = Enumerable.Range( 0, callers ).Select( c => new Thread( () =>
				{
					var random = new Random( round * 1000 + c );
					foreach ( var f in files.OrderBy( _ => random.Next() ) )
					{
						try
						{
							var got = Fields( f.Compiler.ReflectLayout( f.Path, f.Declaration ) );
							if ( got != expected[f.Path] ) failures.Add( $"{f.Path}: {got} rather than {expected[f.Path]}" );
						}
						catch ( Exception e )
						{
							failures.Add( $"{f.Path}: {e.Message}" );
						}
					}
				} ) ).ToList();
				threads.ForEach( x => x.Start() );
				threads.ForEach( x => x.Join() );
				Console.WriteLine( $"round {round}: {callers} threads x {files.Length} shaders in {clock.Elapsed.TotalSeconds:F1} s, {SlangApi.Sessions} sessions" );
				Assert.IsTrue( failures.IsEmpty, string.Join( "\n", failures.Take( 10 ) ) );

				// Idle: the threads end and destroy their sessions, down to one; the next round makes them again
				Assert.IsTrue( Wait( () => SlangWorkers.Threads == 1 && SlangApi.Sessions == 1 ), $"round {round}: down to one thread and session ({Left()})" );
			}
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangApi.MaxSessions = max;
		}

		static string Fields( Borealis.Slang.MaterialLayout layout ) => layout is null ? "none" : string.Join( ",", layout.Fields.Select( f => $"{f.Name}:{f.Kind}" ) );
	}

	/// <summary>
	/// Wait for <paramref name="done"/>, up to two minutes. The compile threads run below normal priority: on a machine busy with
	/// other work at normal priority (the CI jobs' other test processes) they run only as the scheduler lets starved threads in,
	/// a few milliseconds every few seconds on Windows, so an idle thread can take tens of seconds to destroy its session and end.
	/// </summary>
	static bool Wait( Func<bool> done )
	{
		var until = DateTime.UtcNow + TimeSpan.FromMinutes( 2 );
		while ( !done() )
		{
			if ( DateTime.UtcNow > until ) return false;
			Thread.Sleep( 50 );
		}

		return true;
	}

	/// <summary>What's left once idle, for a failure's message: a session still in use is a session never given back, not a slow thread.</summary>
	static string Left() => $"{SlangWorkers.Threads} threads, {SlangApi.Sessions} sessions, {SlangApi.InUse} in use";
}
