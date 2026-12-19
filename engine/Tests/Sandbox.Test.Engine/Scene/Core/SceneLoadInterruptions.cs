using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace SceneTests.Core;

/// <summary>
/// Pins loads that are interrupted: a newer load takes over from one in progress once it's ready to build, a load that
/// comes to nothing leaves loading be, additive loads go alongside, and destroying the scene stops a load.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SceneLoadInterruptionTest : SceneTest
{
	/// <summary>
	/// Runs async continuations on the test thread, a batch per frame, like the main thread.
	/// </summary>
	sealed class FramePump : SynchronizationContext
	{
		readonly Queue<(SendOrPostCallback Callback, object State)> _queue = new();

		public override void Post( SendOrPostCallback d, object state )
		{
			lock ( _queue ) _queue.Enqueue( (d, state) );
		}

		public override void Send( SendOrPostCallback d, object state ) => d( state );

		public override SynchronizationContext CreateCopy() => this;

		public void RunUntil( Func<bool> done )
		{
			var timer = System.Diagnostics.Stopwatch.StartNew();

			while ( !done() && timer.Elapsed.TotalSeconds < 5 )
			{
				(SendOrPostCallback Callback, object State)[] frame;
				lock ( _queue )
				{
					frame = _queue.ToArray();
					_queue.Clear();
				}

				foreach ( var item in frame )
					item.Callback( item.State );

				if ( frame.Length == 0 )
					Thread.Sleep( 1 );
			}

			Assert.IsTrue( done(), "Timed out" );
		}
	}

	SynchronizationContext _previousContext;
	FramePump _pump;
	Scene _scene;
	IDisposable _scope;
	AfterLoadProbe _probe;

	[TestInitialize]
	public void Setup()
	{
		_previousContext = SynchronizationContext.Current;
		_pump = new FramePump();
		SynchronizationContext.SetSynchronizationContext( _pump );

		_scene = new Scene();
		_scope = _scene.Push();

		// Survives every load, counting the loads that finished
		var go = _scene.CreateObject();
		go.Flags |= GameObjectFlags.DontDestroyOnLoad;
		_probe = go.Components.Create<AfterLoadProbe>();
	}

	[TestCleanup]
	public void Cleanup()
	{
		if ( _scene.IsValid() ) _scene.Destroy();
		_scope.Dispose();

		SynchronizationContext.SetSynchronizationContext( _previousContext );
		LoadingScreen.IsVisible = false;
	}

	static readonly FieldInfo LoadingScreenShown = typeof( LoadingScreen ).GetField( "_shown", BindingFlags.NonPublic | BindingFlags.Static );

	/// <summary>
	/// Have the loading screen nearly in, so loads wait a moment for it - long enough to interrupt them before they build.
	/// </summary>
	static void IntroAlmostDone()
	{
		LoadingScreen.IsVisible = true;
		LoadingScreenShown.SetValue( null, (RealTimeSince)0.55f );
	}

	static SceneLoadOptions Options( string objectName, bool loadingScreen = true, bool additive = false )
	{
		var file = new SceneFile
		{
			GameObjects = [Sandbox.Json.ParseToJsonObject( $"{{ \"__guid\": \"{Guid.NewGuid()}\", \"Name\": \"{objectName}\", \"Enabled\": true }}" )]
		};
		file.RegisterWeakResourceId( $"interrupt_{objectName}.scene" );

		var options = new SceneLoadOptions { ShowLoadingScreen = loadingScreen, IsAdditive = additive };
		options.SetScene( file );
		return options;
	}

	int Count( string name ) => _scene.Directory.FindByName( name ).Count();

	/// <summary>
	/// A load started while another is in progress takes over, whether it's async or blocking: the older one never builds
	/// and is cancelled. Loading finishes once, for the newer one.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void NewerLoadTakesOver( bool blocking )
	{
		IntroAlmostDone();
		var older = _scene.LoadAsync( Options( $"older_{blocking}" ) );
		var newer = blocking ? Task.FromResult( _scene.Load( Options( $"newer_{blocking}" ) ) ) : _scene.LoadAsync( Options( $"newer_{blocking}" ) );

		_pump.RunUntil( () => older.IsCompleted && newer.IsCompleted && !_scene.IsLoading );

		Assert.IsTrue( older.IsCanceled );
		Assert.IsTrue( newer.Result );
		Assert.AreEqual( 0, Count( $"older_{blocking}" ) );
		Assert.AreEqual( 1, Count( $"newer_{blocking}" ) );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// A newer load that fails before an older one built leaves nothing loaded - the older one was superseded and is
	/// cancelled, the scene is untouched and nothing says a load finished.
	/// </summary>
	[TestMethod]
	public void FailedNewerLoadCancelsLoading()
	{
		var existing = _scene.CreateObject();

		IntroAlmostDone();
		var older = _scene.LoadAsync( Options( "superseded" ) );
		var newer = _scene.LoadAsync( new SceneLoadOptions() );

		_pump.RunUntil( () => older.IsCompleted && newer.IsCompleted && !_scene.IsLoading );

		Assert.IsTrue( older.IsCanceled );
		Assert.IsFalse( newer.Result );
		Assert.IsTrue( existing.IsValid );
		Assert.AreEqual( 0, Count( "superseded" ) );
		Assert.AreEqual( 0, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// A newer load that fails after an older one built never took over - the older one's loading still finishes, and
	/// takes the loading screen down.
	/// </summary>
	[TestMethod]
	public void FailedNewerLoadLetsLoadingFinish()
	{
		var hold = new TaskCompletionSource();

		LoadingScreen.SkipIntro();
		var older = _scene.LoadAsync( Options( "built" ) );
		_scene.AddLoadingTask( new LoadingContext { Task = hold.Task } );
		_pump.RunUntil( () => Count( "built" ) == 1 );

		var newer = _scene.LoadAsync( new SceneLoadOptions() );
		_pump.RunUntil( () => newer.IsCompleted );

		Assert.IsFalse( newer.Result );
		Assert.IsTrue( _scene.IsLoading );
		Assert.IsTrue( LoadingScreen.IsVisible );

		hold.SetResult();
		_pump.RunUntil( () => older.IsCompleted && !_scene.IsLoading );

		Assert.IsTrue( older.Result );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
		Assert.IsFalse( LoadingScreen.IsVisible );
	}

	/// <summary>
	/// A newer load that takes over from one whose components are still loading doesn't inherit their loading: the
	/// replaced scene's objects are gone, and one of them failing afterwards doesn't fail the newer load.
	/// </summary>
	[TestMethod]
	public void TakeoverDropsReplacedSceneLoadingTasks()
	{
		var source = new Scene();
		SceneFile file;
		using ( source.Push() )
		{
			var stale = source.CreateObject();
			stale.Name = "stale_loader";
			stale.Components.Create<SceneTests.Components.LoadProbe>();
			file = source.CreateSceneFile();
		}
		source.Destroy();
		file.RegisterWeakResourceId( "interrupt_stale_loader.scene" );

		var olderOptions = new SceneLoadOptions { ShowLoadingScreen = true };
		olderOptions.SetScene( file );

		LoadingScreen.SkipIntro();
		var older = _scene.LoadAsync( olderOptions );
		_pump.RunUntil( () => Count( "stale_loader" ) == 1 && _scene.HasLoadingTasks );

		var probe = _scene.GetAllComponents<SceneTests.Components.LoadProbe>().Single();

		var newer = _scene.LoadAsync( Options( "replacement" ) );
		_pump.RunUntil( () => Count( "replacement" ) == 1 );

		Assert.AreEqual( 0, Count( "stale_loader" ) );

		// the replaced scene's component gives up on its load
		probe.Completion.SetException( new Component.SceneLoadException( "stale map" ) );

		_pump.RunUntil( () => older.IsCompleted && newer.IsCompleted && !_scene.IsLoading );

		Assert.IsTrue( older.IsCanceled );
		Assert.IsNull( _scene.LoadingFailure );
		Assert.IsTrue( newer.Result );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// A load without the loading screen that takes over from loading in progress takes the screen down - nothing else will.
	/// </summary>
	[TestMethod]
	public void TakeoverWithoutLoadingScreenHidesIt()
	{
		var hold = new TaskCompletionSource();

		LoadingScreen.SkipIntro();
		var older = _scene.LoadAsync( Options( "shown" ) );
		_scene.AddLoadingTask( new LoadingContext { Task = hold.Task } );
		_pump.RunUntil( () => Count( "shown" ) == 1 );

		Assert.IsTrue( _scene.Load( Options( "unshown", loadingScreen: false ) ) );
		hold.SetResult();
		_pump.RunUntil( () => older.IsCompleted );

		Assert.IsTrue( older.IsCanceled );
		Assert.IsFalse( _scene.IsLoading );
		Assert.IsFalse( LoadingScreen.IsVisible );
		Assert.AreEqual( 0, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// An additive load goes alongside a load in progress rather than taking over from it - even with a loading screen,
	/// and even when it fails, like a system scene that isn't there.
	/// </summary>
	[TestMethod]
	public void AdditiveLoadDoesntInterrupt()
	{
		IntroAlmostDone();
		var load = _scene.LoadAsync( Options( "main" ) );

		Assert.IsTrue( _scene.Load( Options( "additive", additive: true ) ) );
		Assert.IsFalse( _scene.Load( new SceneLoadOptions { IsAdditive = true } ) );
		Assert.IsTrue( _scene.IsLoading );
		Assert.IsTrue( LoadingScreen.IsVisible );

		_pump.RunUntil( () => load.IsCompleted && !_scene.IsLoading );

		Assert.IsTrue( load.Result );
		Assert.AreEqual( 1, Count( "main" ) );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// Cancelling a load ends it, cancelled, with the loading screen down and loading stopped. Before it's built the scene's
	/// left as it was; after, it's left built but never finishes. Loading started afterwards still finishes.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CancelledLoadEnds( bool built )
	{
		var existing = _scene.CreateObject();
		var hold = new TaskCompletionSource();
		using var cancel = new CancellationTokenSource();

		if ( built ) LoadingScreen.SkipIntro(); else IntroAlmostDone();
		var load = _scene.LoadAsync( Options( $"cancelled_{built}" ), cancel.Token );
		_scene.AddLoadingTask( new LoadingContext { Task = hold.Task } );

		if ( built ) _pump.RunUntil( () => Count( $"cancelled_{built}" ) == 1 );
		cancel.Cancel();
		_pump.RunUntil( () => load.IsCompleted );

		Assert.IsTrue( load.IsCanceled );
		Assert.AreEqual( !built, existing.IsValid );
		Assert.AreEqual( built ? 1 : 0, Count( $"cancelled_{built}" ) );
		Assert.IsFalse( _scene.IsLoading );
		Assert.IsFalse( LoadingScreen.IsVisible );
		Assert.AreEqual( 0, _probe.AfterLoadCalls );

		hold.SetResult();
		var loading = _scene.WaitForLoading();
		_pump.RunUntil( () => loading.IsCompleted );

		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// Destroying the scene stops a load in progress, which is cancelled.
	/// </summary>
	[TestMethod]
	public void DestroyingSceneStopsLoad()
	{
		IntroAlmostDone();
		var load = _scene.LoadAsync( Options( "destroyed" ) );
		_scene.Destroy();

		_pump.RunUntil( () => load.IsCompleted );

		Assert.IsTrue( load.IsCanceled );
	}
}
