using System;
using Sandbox.Internal;
using Sandbox.Tasks;

namespace SceneTests.Core;

/// <summary>
/// Counts <see cref="ISceneLoadingEvents.AfterLoad"/>, which only fires once a load has finished.
/// </summary>
public class AfterLoadProbe : Component, ISceneLoadingEvents
{
	public int AfterLoadCalls;

	void ISceneLoadingEvents.AfterLoad( Scene scene ) => AfterLoadCalls++;
}

/// <summary>
/// Fails its load - straight from OnLoad, or from its task once it's awaited something.
/// </summary>
public class FailsToLoadComponent : Component
{
	[Property] public string Reason { get; set; }
	[Property] public bool Later { get; set; }

	protected override Task OnLoad( LoadingContext context ) => Later ? FailLater() : throw new SceneLoadException( Reason );

	async Task FailLater()
	{
		await Task.Yield();
		throw new SceneLoadException( Reason );
	}
}

/// <summary>
/// Throws something that isn't a <see cref="Component.SceneLoadException"/> from its load.
/// </summary>
public class BuggyLoadComponent : Component
{
	protected override async Task OnLoad( LoadingContext context )
	{
		await Task.Yield();
		throw new InvalidOperationException( "a bug" );
	}
}

/// <summary>
/// Starts the scene loading from its first update, with a loading task that stays pending until released.
/// </summary>
public class StartsLoadingOnUpdate : Component, IUpdateSubscriber
{
	public readonly TaskCompletionSource Release = new();
	bool _started;

	protected override void OnUpdate()
	{
		if ( _started ) return;
		_started = true;

		Scene.StartLoading();
		Scene.AddLoadingTask( new LoadingContext { Task = Release.Task } );
	}
}

/// <summary>
/// Pins the loading phase: it waits for the loading tasks, then finishes with AfterLoad - unless it was
/// cancelled, or a task threw a <see cref="Component.SceneLoadException"/>, which fails the load with its message.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SceneLoadingPhaseTest : SceneTest
{
	Scene _scene;
	IDisposable _scope;
	AfterLoadProbe _probe;

	[TestInitialize]
	public void CreateScene()
	{
		_scene = new Scene();
		_scope = _scene.Push();
		_probe = _scene.CreateObject().Components.Create<AfterLoadProbe>();
	}

	[TestCleanup]
	public void DestroyScene()
	{
		_scene.Destroy();
		_scope.Dispose();
		LoadingScreen.IsVisible = false;
	}

	/// <summary>
	/// Run a whole loading phase, with these components loading in it.
	/// </summary>
	void RunLoading( params Component[] loaders ) => AsyncPump.RunSynchronously( async () =>
	{
		_scene.StartLoading();

		using ( CallbackBatch.Batch() )
		{
			foreach ( var loader in loaders )
				loader.OnLoadInternal();
		}

		await _scene.WaitForLoading();
	} );

	/// <summary>
	/// Loading waits for its tasks and then fires AfterLoad once. Starting again while loading does nothing.
	/// </summary>
	[TestMethod]
	public void LoadingFinishesAfterItsTasks()
	{
		var task = new TaskCompletionSource();

		AsyncPump.RunSynchronously( async () =>
		{
			Assert.IsTrue( _scene.StartLoading() );
			Assert.IsFalse( _scene.StartLoading() );
			_scene.AddLoadingTask( new LoadingContext { Task = task.Task } );

			await Task.Yield();
			await Task.Yield();

			Assert.IsTrue( _scene.IsLoading );
			Assert.AreEqual( 0, _probe.AfterLoadCalls );

			// Waiting once it's finished would start another load
			var loading = _scene.WaitForLoading();
			task.SetResult();
			await loading;
		} );

		Assert.IsFalse( _scene.IsLoading );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// A cancelled load still waits for its tasks, but never says it finished. The next load isn't cancelled.
	/// </summary>
	[TestMethod]
	public void CancelledLoadDoesntFinish()
	{
		AsyncPump.RunSynchronously( () =>
		{
			_scene.StartLoading();
			_scene.CancelLoading();
			return _scene.WaitForLoading();
		} );

		Assert.AreEqual( 0, _probe.AfterLoadCalls );

		RunLoading();
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}

	/// <summary>
	/// A failed task ends the load without finishing it, with its reason - even once checking <see cref="Scene.IsLoading"/>
	/// has cleared it out. The failure belongs to that load: the next one finishes as normal.
	/// </summary>
	[TestMethod]
	public void FailedTaskFailsTheLoad()
	{
		AsyncPump.RunSynchronously( () =>
		{
			_scene.StartLoading();
			_scene.AddLoadingTask( new LoadingContext { Task = Task.CompletedTask, FailReason = "can't load this" } );

			Assert.IsTrue( _scene.IsLoading );
			return _scene.WaitForLoading();
		} );

		Assert.AreEqual( 0, _probe.AfterLoadCalls );
		Assert.AreEqual( "can't load this", _scene.LoadingFailure );

		RunLoading();
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
		Assert.IsNull( _scene.LoadingFailure );
	}

	/// <summary>
	/// A component that throws a <see cref="Component.SceneLoadException"/> fails the load - whether it throws from OnLoad
	/// itself, before there's a task, or from its task.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SceneLoadExceptionFailsTheLoad( bool later )
	{
		var loader = _scene.CreateObject().Components.Create<FailsToLoadComponent>();
		loader.Reason = "can't load this";
		loader.Later = later;

		RunLoading( loader );

		Assert.AreEqual( 0, _probe.AfterLoadCalls );
		Assert.AreEqual( "can't load this", _scene.LoadingFailure );
	}

	/// <summary>
	/// Any other exception from a component's load is just logged - one buggy component doesn't stop the scene loading.
	/// </summary>
	[TestMethod]
	public void OtherExceptionsDontFailTheLoad()
	{
		RunLoading( _scene.CreateObject().Components.Create<BuggyLoadComponent>() );

		Assert.AreEqual( 1, _probe.AfterLoadCalls );
		Assert.IsNull( _scene.LoadingFailure );
	}

	/// <summary>
	/// A tick that starts loading ticks again without advancing time a second time. The game advances
	/// the scene's time first and ticks with no delta.
	/// </summary>
	[TestMethod]
	public void TickThatStartsLoadingDoesNotAdvanceTimeAgain()
	{
		var loader = _scene.CreateObject().Components.Create<StartsLoadingOnUpdate>();

		AsyncPump.RunSynchronously( async () =>
		{
			var before = _scene.TimeNow;

			_scene.GameTick( 0 );

			Assert.IsTrue( _scene.IsLoading );
			Assert.AreEqual( before, _scene.TimeNow );

			loader.Release.SetResult();
			await _scene.WaitForLoading();
		} );

		Assert.IsFalse( _scene.IsLoading );
	}

	/// <summary>
	/// Options to load the scene <paramref name="build"/> creates.
	/// </summary>
	static SceneLoadOptions Options( Action<Scene> build )
	{
		var source = new Scene();
		SceneFile file;

		using ( source.Push() )
		{
			build( source );
			file = source.CreateSceneFile();
		}

		source.Destroy();

		var options = new SceneLoadOptions();
		options.SetScene( file );
		return options;
	}

	/// <summary>
	/// LoadAsync returns false when a component fails to load.
	/// </summary>
	[TestMethod]
	public void LoadAsyncFailsWithItsComponents()
	{
		var options = Options( scene => scene.CreateObject().Components.Create<FailsToLoadComponent>().Reason = "can't load this" );

		Assert.IsFalse( AsyncPump.RunSynchronously( () => _scene.LoadAsync( options ) ) );
		Assert.AreEqual( "can't load this", _scene.LoadingFailure );
	}

	/// <summary>
	/// Load returns once the scene is built, and its loading finishes afterwards.
	/// </summary>
	[TestMethod]
	public void LoadReturnsOnceBuilt()
	{
		_probe.GameObject.Flags |= GameObjectFlags.DontDestroyOnLoad;

		AsyncPump.RunSynchronously( async () =>
		{
			Assert.IsTrue( _scene.Load( Options( scene => scene.CreateObject().Name = "Built" ) ) );
			Assert.AreEqual( 1, _scene.Directory.FindByName( "Built" ).Count() );
			Assert.IsTrue( _scene.IsLoading );
			Assert.AreEqual( 0, _probe.AfterLoadCalls );

			await _scene.WaitForLoading();
		} );

		Assert.IsFalse( _scene.IsLoading );
		Assert.AreEqual( 1, _probe.AfterLoadCalls );
	}
}
