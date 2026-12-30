using Sandbox.Diagnostics;
using Sandbox.Engine;
using Sandbox.Tasks;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace EngineTests;

[TestClass]
public class AsyncTaskTest
{
	private TaskSource TaskSource;

	sealed class CallbackCompiler( Func<Task<bool>> callback ) : ResourceCompiler
	{
		protected override Task<bool> Compile() => callback();
	}

	sealed class CallbackTextureGenerator( Func<Task> callback ) : TextureGenerator
	{
		protected override async ValueTask<Texture> CreateTexture( Options options, CancellationToken ct )
		{
			await callback();

			// This test checks scheduling without allocating a native texture.
			return null;
		}
	}

	/// <summary>
	/// Compiler texture callbacks and nested child compiles retain the engine main thread
	/// before and after asynchronous work, without dispatching to the blocked engine queue.
	/// </summary>
	[TestMethod]
	public void TextureCompilationPreservesMainThread()
	{
		ThreadSafe.AssertIsMainThread();
		var previous = SynchronizationContext.Current;
		var childCompleted = false;
		var child = new CallbackCompiler( async () =>
		{
			Assert.IsTrue( ThreadSafe.IsMainThread );
			await Task.Yield();
			Assert.IsTrue( ThreadSafe.IsMainThread );
			childCompleted = true;
			return true;
		} );
		var generator = new CallbackTextureGenerator( async () =>
		{
			Assert.IsTrue( ThreadSafe.IsMainThread );
			var context = SynchronizationContext.Current;
			await Task.Yield();
			await Task.Run( () => Assert.IsFalse( ThreadSafe.IsMainThread ) );
			Assert.IsTrue( ThreadSafe.IsMainThread );

			// Check completion first so a regression fails instead of blocking the test.
			Assert.IsTrue( MainThread.Wait().IsCompleted );
			await MainThread.Wait();
			Assert.IsTrue( child.CompileInternal() );
			Assert.AreSame( context, SynchronizationContext.Current );
		} );
		CallbackCompiler compiler = null;
		compiler = new CallbackCompiler( async () =>
		{
			await generator.CreateAsync( new ResourceGenerator.Options { ForDisk = true, Compiler = compiler }, default );
			Assert.IsTrue( ThreadSafe.IsMainThread );
			return true;
		} );

		Assert.IsTrue( compiler.CompileInternal() );
		Assert.IsTrue( childCompleted );
		Assert.AreSame( previous, SynchronizationContext.Current );
	}

	/// <summary>
	/// A native callback can await the main thread inside a private pump without leaving that pump.
	/// Frame waits must still yield to the engine queue.
	/// </summary>
	[TestMethod]
	public void MainThreadSwitchInsideAsyncPump()
	{
		ThreadSafe.AssertIsMainThread();
		var previous = SynchronizationContext.Current;

		AsyncPump.RunSynchronously( async () =>
		{
			var context = SynchronizationContext.Current;
			Assert.IsTrue( MainThread.Wait().IsCompleted );
			Assert.IsTrue( GameTask.MainThread().IsCompleted );
			Assert.IsFalse( new SyncTask( SyncContext.MainThread ).IsCompleted );

			await MainThread.Wait();
			await Task.Yield();
			await GameTask.MainThread();

			Assert.AreSame( context, SynchronizationContext.Current );
			ThreadSafe.AssertIsMainThread();
		} );

		Assert.AreSame( previous, SynchronizationContext.Current );
	}

	/// <summary>
	/// Scene loading runs inside a main thread continuation, where a blocking wait can't pump
	/// the queue, so <see cref="GameTask.RunInThreadAsync{T}(Func{T})"/> must complete without
	/// hopping back to the main thread or <c>.Result</c> deadlocks the editor on open.
	/// </summary>
	[TestMethod]
	public void RunInThreadCanBeBlockedOnFromMainThreadQueue()
	{
		var failures = new List<string>();
		var finished = false;

		// Each worker is held until RunInThreadAsync has returned, so its internal await has
		// already captured the main thread context before the work can complete.
		void Expect( string name, Func<ManualResetEventSlim, Task> start )
		{
			var gate = new ManualResetEventSlim();
			var task = start( gate );

			if ( task.IsCompleted )
			{
				gate.Set();
				failures.Add( $"{name} completed before its worker was released" );
				return;
			}

			gate.Set();

			if ( !task.Wait( 2000 ) )
			{
				failures.Add( $"{name} deadlocked when blocked on from the main thread queue" );
				return;
			}

			if ( task is Task<int> typed && typed.Result != 42 )
				failures.Add( $"{name} returned {typed.Result}" );
		}

		SyncContext.MainThread.Post( _ =>
		{
			if ( SynchronizationContext.Current != SyncContext.MainThread )
				failures.Add( "callback did not run with the main thread synchronization context" );

			Expect( "RunInThreadAsync(Action)", gate => GameTask.RunInThreadAsync( () => { gate.Wait( 5000 ); } ) );
			Expect( "RunInThreadAsync(Func<T>)", gate => GameTask.RunInThreadAsync( () => { gate.Wait( 5000 ); return 42; } ) );
			Expect( "RunInThreadAsync(Func<Task>)", gate => GameTask.RunInThreadAsync( () => Task.Run( () => { gate.Wait( 5000 ); } ) ) );
			Expect( "RunInThreadAsync(Func<Task<T>>)", gate => GameTask.RunInThreadAsync( () => Task.Run( () => { gate.Wait( 5000 ); return 42; } ) ) );

			finished = true;
		}, null );

		SyncContext.MainThread.ProcessQueue();

		Assert.IsTrue( finished, "main thread callback did not finish" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
	}

	/// <summary>
	/// The resource system logs a missing file in the middle of its update, when another thread can have the console. Waiting
	/// for it must not run queued main thread work: a Workshop install in there reloads resources, which is fatal inside an
	/// update. It has to make that call once the update is over.
	/// </summary>
	[TestMethod]
	public void LoggingInsideAResourceUpdateRunsNoQueuedWork()
	{
		ThreadSafe.AssertIsMainThread();

		// An item with a file for a resident model, which its install reloads. The folder's own files don't matter. No other
		// test here uses this model, a reload drops what's cached on one.
		const string linked = "models/dev/plane_large.vmdl";
		var model = Model.Load( linked );
		var source = EngineFileSystem.CoreContent.GetFullPath( linked );
		Assert.IsNotNull( source );
		var folder = EngineFileSystem.CoreContent.GetFullPath( "models/dev/new_model/maya" );
		using var content = SyncContext.RunBlocking( WorkshopFileSystem.OpenInstalledAsync( 7005, folder, default, itemMetadata: "{\"TypeName\":\"map\"}" ) );
		content.Assets.Source.Redirect.AddAbsFile( linked, source );

		using var context = SyncContext.Scope( SyncContext.MainThread );
		using var cancel = new CancellationTokenSource();
		var mounted = new AggregateFileSystem();
		var game = new GlobalContext { TypeLibrary = new Sandbox.Internal.TypeLibrary(), FileMount = mounted };
		using var gameScope = new GlobalContext.GlobalContextScope( game );
		var opened = new TaskCompletionSource<WorkshopFileSystem>( TaskCreationOptions.RunContinuationsAsynchronously );
		var items = new WorkshopItems( ( _, _ ) => opened.Task );
		var entry = items.StringTable.Set( "7005", new WorkshopItems.ItemInfo { Id = 7005, TypeName = "map", ResourcesReady = true } );
		var install = items.InstallAsync( entry, loadResources: true, cancel.Token );

		using var arrived = new ManualResetEventSlim(); // the update's line is about to go to the console
		using var held = new ManualResetEventSlim(); // the other thread has the console
		using var reached = new ManualResetEventSlim(); // the install got to its reload inside the update
		using var released = new ManualResetEventSlim(); // the other thread is about to let the console go

		// Takes the console when the update's line needs it, until the install gets to its reload or half a second is up. A wait
		// that runs queued work looks for some every 2ms.
		var holder = Task.Run( () =>
		{
			if ( !arrived.Wait( 10000 ) ) return;

			lock ( Console.Out )
			{
				held.Set();
				reached.Wait( 500 );
				released.Set();
			}
		} );

		// The rest is the main thread's alone. Native code doesn't say whether the resource system's update guard is set, but the
		// line about a missing file only comes from inside it (CLoadingResource::OnResourceDataLoaded), so it's set while that
		// line is being written.
		var main = Thread.CurrentThread;
		var updating = false;
		var waited = false;
		var revision = 0;
		var writing = new StringBuilder(); // what the update is in the middle of writing
		string logged = null;
		string reloadDuring = null;
		bool? reloaded = null;

		var (begin, end, scopesActive) = (ProfileServices.Begin, ProfileServices.End, ProfileServices.ScopesActive);
		var (capture, printToConsole) = (Logging.Capture, Logging.PrintToConsole);
		var manifest = NativeEngine.g_pResourceSystem.LoadResourceInManifest( "models/tests/missing_while_the_log_is_held.vmdl" );

		// The log calls this with its own lock taken, adds the line to what it returns and then writes the line to the console
		StringBuilder OnCapture()
		{
			if ( Thread.CurrentThread != main || !updating || arrived.IsSet ) return null;

			using var noContext = SyncContext.Scope( null );
			arrived.Set();
			held.Wait( 5000 );
			return writing;
		}

		// The line is out. The other thread already had the console when it was due, so it can't be out until that thread let go.
		void OnEmitted( LogEvent _ )
		{
			if ( Thread.CurrentThread != main || writing.Length == 0 ) return;

			logged = writing.ToString();
			waited = released.IsSet;
			writing.Clear();
		}

		// The install opens this scope around its ReloadSymlinkedResidentResources call alone, so this is the last stop before
		// native code
		const ulong reloading = ulong.MaxValue;
		ulong OnBegin( uint scope, uint label )
		{
			if ( Thread.CurrentThread != main || NativeEngine.Profiler.GetScopeName( scope ) != "WorkshopItems.ReloadSymlinkedResources" ) return begin( scope, label );

			if ( !updating )
			{
				revision = model.Revision;
				return reloading;
			}

			// Fatal in here, so note what the update is in the middle of and end the install instead of making the call
			reloadDuring = writing.ToString();
			cancel.Cancel();
			reached.Set();
			throw new OperationCanceledException( cancel.Token );
		}

		void OnEnd( ulong token )
		{
			if ( token == reloading ) reloaded = model.Revision != revision;
			else end( token );
		}

		try
		{
			Logging.OnEmitted += OnEmitted;
			Logging.Capture = OnCapture;
			Logging.PrintToConsole = true; // as on a dedicated server
			ProfileServices.Begin = OnBegin;
			ProfileServices.End = OnEnd;
			ProfileServices.ScopesActive = true;

			// The item's files are there, which leaves the rest of its install queued on the main thread
			opened.SetResult( content );

			// Each call is one native update, so what runs on this thread before it returns runs inside that update
			for ( var i = 0; i < 5000 && !NativeEngine.g_pResourceSystem.IsManifestLoaded( manifest ); ++i )
			{
				updating = true;
				NativeEngine.g_pResourceSystem.UpdateSimple();
				updating = false;
				Thread.Sleep( 1 );
			}

			Assert.IsNull( reloadDuring, $"the install was about to reload resources inside the resource update, which was writing: {reloadDuring}" );
			Assert.IsTrue( logged?.Contains( "Error loading resource file" ) == true, $"expected the resource update to log the missing file first, got: {logged}" );
			Assert.IsTrue( waited, "the resource update should have waited for the thread that had the console" );
			Assert.IsNull( reloaded, "the install should still be queued" );

			Assert.IsTrue( SyncContext.RunBlocking( install.WaitAsync( TimeSpan.FromSeconds( 5 ) ) ), "the install should finish once the update is over" );
			Assert.IsTrue( reloaded == true, "the install's own reload call should have loaded the linked model again" );
		}
		finally
		{
			(Logging.Capture, Logging.PrintToConsole) = (capture, printToConsole);
			Logging.OnEmitted -= OnEmitted;
			(ProfileServices.Begin, ProfileServices.End, ProfileServices.ScopesActive) = (begin, end, scopesActive);

			// An install that never got to run ends here, cancelled. The item takes its link with it.
			cancel.Cancel();
			arrived.Set();
			reached.Set();
			holder.Wait( 5000 );
			SyncContext.MainThread.ProcessQueue();
			items.Clear();
			NativeEngine.g_pResourceSystem.DestroyResourceManifest( manifest );
			game.Shutdown();
			mounted.Dispose();
		}
	}

	/// <summary>
	/// The cancellation-swallowing tasks in <see cref="TaskCancel3"/> and <see cref="TaskCancel4"/>
	/// loop forever by design. Without an exit they outlive their test and keep getting pumped by
	/// every later test that processes the main thread queue - this flag lets cleanup kill them.
	/// </summary>
	private static volatile bool _stopZombies;

	[TestInitialize]
	public void TestInitialize()
	{
		_stopZombies = false;

		SyncContext.Init();
		SyncContext.Reset();

		TaskSource = new TaskSource( 0 );
	}

	/// <summary>
	/// Signals any zombie tasks left behind by the test to exit, then pumps the main
	/// thread queue so they actually get a chance to observe the flag and die.
	/// </summary>
	[TestCleanup]
	public void TestCleanup()
	{
		_stopZombies = true;

		for ( var i = 0; i < 10; ++i )
		{
			Thread.Sleep( 10 );
			SyncContext.MainThread.ProcessQueue();
		}
	}

	private void Reset()
	{
		GlobalContext.Current.Reset();

		SyncContext.Reset();

		// Give tasks time to handle being cancelled

		for ( var i = 1; i <= 10; ++i )
		{
			Console.WriteLine( $"Reset + {i * 10}ms" );
			Thread.Sleep( 10 );
			SyncContext.MainThread.ProcessQueue();
		}
	}

	[TestMethod]
	public void TaskCancel1()
	{
		var task = ExampleTask1Async();

		Reset();

		Assert.IsTrue( task.IsCanceled );
	}

	/// <summary>
	/// A task waiting for the next frame when its game closes ends cancelled with the reset, though no scene ticks to
	/// trigger the frame: before, it (and everything it held, a closed game's whole scene) waited until the next game ran.
	/// </summary>
	[TestMethod]
	public void FrameWaitsEndWhenTheContextResets()
	{
		var frame = FrameLoopAsync( () => TaskSource.Frame() );
		var frameEnd = FrameLoopAsync( () => TaskSource.FrameEnd() );
		var fixedUpdate = FrameLoopAsync( () => TaskSource.FixedUpdate() );
		SyncContext.MainThread.ProcessQueue();
		Assert.IsFalse( frame.IsCompleted || frameEnd.IsCompleted || fixedUpdate.IsCompleted, "waiting for a frame" );

		Reset();

		Assert.IsTrue( frame.IsCanceled, "Frame" );
		Assert.IsTrue( frameEnd.IsCanceled, "FrameEnd" );
		Assert.IsTrue( fixedUpdate.IsCanceled, "FixedUpdate" );
	}

	private static async Task FrameLoopAsync( Func<Task> wait )
	{
		while ( !_stopZombies )
		{
			await wait();
		}
	}

	private Task<string> TaskWithResultAsync()
	{
		return Task.FromResult( "Hello world!" );
	}

	private async Task ExampleTask1Async( int initialDelay = 50 )
	{
		await TaskSource.DelayRealtime( initialDelay );

		while ( true )
		{
			await TaskWithResultAsync();
			await TaskSource.DelayRealtime( 50 );
		}
	}

	[TestMethod]
	public void TaskCancel2()
	{
		Assert.AreEqual( SyncContext.MainThread, SynchronizationContext.Current );

		var tasks = Enumerable.Range( 0, 1_000 ).Select( x => ExampleTask2Async( x * 10 ) ).ToArray();

		for ( var i = 0; i < 20; ++i )
		{
			Thread.Sleep( 10 );
			SyncContext.MainThread.ProcessQueue();
		}

		Reset();

		// The cancellations come in from other threads, which can take longer than Reset waits on a busy machine
		var timeout = System.Diagnostics.Stopwatch.StartNew();
		while ( !tasks.All( x => x.IsCompleted ) && timeout.Elapsed < TimeSpan.FromSeconds( 10 ) )
		{
			Thread.Sleep( 1 );
			SyncContext.MainThread.ProcessQueue();
		}

		foreach ( var task in tasks )
		{
			Assert.IsTrue( task.IsCompleted );
			Assert.IsTrue( task.IsCompletedSuccessfully );
			Assert.IsTrue( task.Result );
		}
	}

	private async Task<bool> ExampleTask2Async( int initialDelay )
	{
		while ( true )
		{
			try
			{
				await ExampleTask1Async( initialDelay );
			}
			catch ( TaskCanceledException )
			{
				Console.WriteLine( $"  Cancelled: {initialDelay}" );
				return true;
			}
		}
	}

	[TestMethod]
	public void TaskCancel3()
	{
		var task = ExampleTask3Async();

		Reset();

		Assert.IsFalse( task.IsCanceled );
	}

	private async Task ExampleTask3Async()
	{
		while ( !_stopZombies )
		{
			try
			{
				await Task.Yield();
				await ExampleTask1Async();
			}
			catch ( TaskCanceledException )
			{
				Console.WriteLine( "I was cancelled!" );
			}
		}
	}

	private static int _counter = 0;

	[TestMethod]
	public void TaskCancel4()
	{
		var task = ExampleTask4Async();

		Reset();

		var counterValue = _counter;

		// Check that the task stalls without pumping engine continuations. The engine
		// synchronization context deliberately processes its queue during timed waits.
		using ( SyncContext.Scope( null ) )
		{
			Assert.IsFalse( task.Wait( 1000 ) );
		}
		Assert.IsTrue( _counter <= counterValue + 1 );
	}

	private async Task ExampleTask4Async()
	{
		var src = TaskSource;

		while ( !_stopZombies )
		{
			try
			{
				await Task.Run( async () =>
				{
					++_counter;
					await src.DelayRealtime( 10 );
				} );
			}
			catch ( TaskCanceledException )
			{
				Console.WriteLine( "I was cancelled!" );
			}
		}
	}

	[TestMethod]
	public void SwitchThreads1()
	{
		var task = ExampleTask5Async();

		for ( var i = 0; i < 100 && !task.IsCompleted; ++i )
		{
			Thread.Sleep( 10 );
			SyncContext.MainThread.ProcessQueue();
		}

		if ( task.Exception != null )
		{
			throw task.Exception;
		}

		Assert.IsTrue( task.IsCompletedSuccessfully );
	}

	private async Task ExampleTask5Async()
	{
		Console.WriteLine( $"Hello from {(ThreadSafe.IsMainThread ? "the main thread" : "a worker thread")}!" );
		ThreadSafe.AssertIsMainThread();

		await GameTask.WorkerThread();

		Console.WriteLine( $"Hello from {(ThreadSafe.IsMainThread ? "the main thread" : "a worker thread")}!" );
		ThreadSafe.AssertIsNotMainThread();

		await GameTask.MainThread();

		Console.WriteLine( $"Hello from {(ThreadSafe.IsMainThread ? "the main thread" : "a worker thread")}!" );
		ThreadSafe.AssertIsMainThread();
	}
}
