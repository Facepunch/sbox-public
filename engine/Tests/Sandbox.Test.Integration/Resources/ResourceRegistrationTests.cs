using System.Threading;

namespace ResourceTests;

[TestClass]
public class ResourceRegistrationTests
{
	/// <summary>
	/// When a resource's index entry has been replaced by another instance registered under the
	/// same path, unregistering the stale instance (e.g. via its finalizer) must not remove the
	/// live resource. Regression test: creating a new prefab left an orphaned empty duplicate
	/// whose finalizer unregistered the live prefab, spamming "Prefab is missing" warnings.
	/// </summary>
	[TestMethod]
	public void UnregisteringStaleDuplicateKeepsLiveResourceRegistered()
	{
		var path = "___stale_duplicate.prefab";

		var stale = new PrefabFile();
		stale.Register( path );

		var live = new PrefabFile();
		live.Register( path );

		try
		{
			Assert.AreSame( live, ResourceLibrary.Get<PrefabFile>( path ) );

			Game.Resources.Unregister( stale );

			Assert.AreSame( live, ResourceLibrary.Get<PrefabFile>( path ), "Unregistering a stale duplicate must not remove the live resource" );
		}
		finally
		{
			Game.Resources.Unregister( live );
		}

		Assert.IsNull( ResourceLibrary.Get<PrefabFile>( path ), "Unregistering the live resource must remove it" );
	}

	/// <summary>
	/// Same identity rule for weak registrations - a stale weak entry replaced by another
	/// instance must not be removed by the stale instance's unregister.
	/// </summary>
	[TestMethod]
	public void UnregisteringStaleDuplicateKeepsLiveWeakResourceRegistered()
	{
		var path = "___stale_weak_duplicate.prefab";

		var stale = new PrefabFile();
		stale.RegisterWeakResourceId( path );

		var live = new PrefabFile();
		live.RegisterWeakResourceId( path );

		try
		{
			Assert.AreSame( live, ResourceLibrary.Get<PrefabFile>( path ) );

			Game.Resources.Unregister( stale );

			Assert.AreSame( live, ResourceLibrary.Get<PrefabFile>( path ), "Unregistering a stale duplicate must not remove the live weak resource" );
		}
		finally
		{
			Game.Resources.Unregister( live );
		}

		Assert.IsNull( ResourceLibrary.Get<PrefabFile>( path ), "Unregistering the live resource must remove it" );
	}

	// A thread of its own, marked as the game window's render thread
	static Task OnRenderThread( System.Action work ) => Task.Factory.StartNew( () => { ThreadSafe.MarkRenderThread(); work(); }, TaskCreationOptions.LongRunning );

	// Waits until it has ended, failed or not, however long that takes: left running, it would register into the next test
	static void Join( Task render ) => Task.WaitAny( render ?? Task.CompletedTask );

	// Fails the test with what the work threw, where using the index beside another thread is what throws
	static void AssertNoThrow( System.Action work, string message )
	{
		try { work(); }
		catch ( System.Exception e ) { Assert.IsNull( e, $"{message}: {e}" ); }
	}

	// As the render target pool makes a new one
	static Texture MakeTarget( string name ) => Texture.CreateRenderTarget().WithSize( 8, 8 ).WithFormat( ImageFormat.RGBA8888 ).Create( name );

#pragma warning disable CS0618 // Type or member is obsolete
	/// <summary>
	/// A scene model's native callback makes and registers its animation graph on the main thread, while the render thread
	/// registers the render targets it makes. Regression test: the two corrupted the plain dictionaries of the weak index,
	/// after which registering a graph threw. Inside the callback that ended the process.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void AnimationGraphsRegisterWhileRenderThreadRegistersTargets()
	{
		ThreadSafe.MarkMainThread();
		MainThread.RunMainThreadQueues();
		var human = Model.Load( "models/citizen_human/human.vmdl" );
		var shared = human.AnimGraph;
		var binding = shared.native.GetBindingPtr().ToInt64();
		var graphs = new System.Collections.Generic.List<AnimationGraph>();
		var world = new SceneWorld();
		using var stop = new CancellationTokenSource( 30000 );
		using var start = new Barrier( 2 );
		Task render = null;
		// An index of its own, as a failure leaves it corrupted
		var context = Sandbox.Engine.GlobalContext.Current;
		var resources = context.ResourceSystem;
		context.ResourceSystem = new ResourceSystem();
		try
		{
			// Native calls back, and a graph without a wrapper gets one, registered in the weak index
			NativeResourceCache.Remove( binding );
			var body = new SceneModel( world, human, Transform.Zero );
			Assert.IsNotNull( body.AnimationGraph );
			Assert.AreSame( body.AnimationGraph, Game.Resources.Get<AnimationGraph>( shared.ResourcePath ), "the callback registers its graph" );
			body.Delete();
			// Collected resources leave free slots in the index, which both threads then take
			foreach ( var texture in Enumerable.Range( 0, 2000 ).Select( i => MakeTarget( $"overlap_collected_{i}" ) ).ToArray() ) texture.Destroy();
			int targets = 0, registered = 0;
			render = OnRenderThread( () =>
			{
				start.SignalAndWait( stop.Token );
				for ( int i = 0; !stop.IsCancellationRequested; i++ )
				{
					ThreadSafe.AssertIsMainThread(); // Passes here, so in RegisterWeak it wouldn't keep the render thread out
					var target = MakeTarget( $"overlap_target_{i}" );
					Assert.AreSame( target, Game.Resources.Get<Texture>( target.ResourcePath ), "a registered target was lost" );
					target.Destroy(); // As its finalizer does: the main thread unregisters it
					Interlocked.Increment( ref targets );
					// Never so far ahead that the main thread can't empty its queue. Sleeping here or there could take a timer tick per graph
					for ( var spin = new SpinWait(); i >= 256 * (Volatile.Read( ref registered ) + 1) && !stop.IsCancellationRequested; ) spin.SpinOnce( sleep1Threshold: -1 );
				}
			} );
			// The callback's body, called from here because a throw inside native ends the process
			Assert.IsTrue( start.SignalAndWait( 10000 ), "the render thread started" );
			for ( int i = 0; i < 2000; i++ )
			{
				MainThread.RunMainThreadQueues();
				var before = Volatile.Read( ref targets );
				NativeResourceCache.Remove( binding );
				AssertNoThrow( () => graphs.Add( AnimationGraph.FromNative( human.native.GetAnimationGraph(), $"overlap_graph_{i}.vanmgrph" ) ), "registering the callback's graph threw" );
				Interlocked.Increment( ref registered );
				// Another target before the next graph. If one failed, the graphs go on: the index it left may throw for them too
				for ( var spin = new SpinWait(); Volatile.Read( ref targets ) <= before && !render.IsCompleted; ) spin.SpinOnce( sleep1Threshold: -1 );
				Assert.IsTrue( Volatile.Read( ref targets ) > before || render.IsFaulted, $"no target was registered beside graph {i}" );
			}
			stop.Cancel();
			AssertNoThrow( () => render.Wait(), "registering a render target failed" );
			AssertNoThrow( () => graphs.ForEach( x => Assert.AreSame( x, Game.Resources.Get<AnimationGraph>( x.ResourcePath ) ) ), "a registered graph was lost" );
		}
		finally
		{
			// The render thread has ended and its targets are unregistered before the other tests' index is back
			stop.Cancel();
			Join( render );
			MainThread.RunMainThreadQueues();
			context.ResourceSystem = resources;
			foreach ( var graph in graphs ) graph.Destroy();
			NativeResourceCache.Add( binding, shared );
			world.Delete();
		}
	}
#pragma warning restore CS0618 // Type or member is obsolete

	/// <summary>
	/// The main thread is part way through the weak index, as when an SVG's reload looks for its textures, when the render
	/// thread registers a target it made. Regression test: adding to the plain dictionary ended the main thread's walk.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void RenderThreadRegistersATargetWhileMainThreadUsesTheWeakIndex()
	{
		ThreadSafe.MarkMainThread();
		const string prefix = "___render_thread_overlap_";
		var first = new PrefabFile();
		first.RegisterWeakResourceId( $"{prefix}a.prefab" );
		var second = new PrefabFile();
		second.RegisterWeakResourceId( $"{prefix}b.prefab" );
		RenderTarget target = null;
		Task render = null;
		try
		{
			using var found = Game.Resources.FindWeakByPathPrefix<PrefabFile>( prefix ).GetEnumerator();
			Assert.IsTrue( found.MoveNext(), "the first resource is found" );
			var one = found.Current;
			// A name of its own, so the pool makes the target and it's a new entry in the index
			render = OnRenderThread( () => target = RenderTarget.GetTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, targetName: $"WeakIndexOverlap{System.Guid.NewGuid():N}" ) );
			Assert.IsTrue( render.Wait( 10000 ), "the render thread made its target" );
			AssertNoThrow( () => Assert.IsTrue( found.MoveNext(), "the second resource is still found" ), "the main thread's walk of the index ended" );
			CollectionAssert.AreEquivalent( new[] { first, second }, new[] { one, found.Current } );
			Assert.IsFalse( found.MoveNext(), "each resource is found once" );
		}
		finally
		{
			Join( render );
			Game.Resources.Unregister( first );
			Game.Resources.Unregister( second );
			// Back to the pool, which lets go of it after a few unused frames
			target?.Dispose();
			for ( int i = 0; i < 8; i++ ) RenderTarget.EndOfFrame();
		}
	}
}
