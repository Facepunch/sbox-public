using Sandbox.Network;

namespace NetSim;

/// <summary>
/// Can't be loaded on a client - like a map the client can't get.
/// </summary>
public class FailsToLoadOnClients : Component
{
	protected override Task OnLoad( LoadingContext context )
	{
		if ( Networking.IsClient )
			throw new SceneLoadException( "Can't load this on clients" );

		return Task.CompletedTask;
	}
}

/// <summary>
/// Can't be loaded anywhere.
/// </summary>
public class FailsToLoadEverywhere : Component
{
	protected override Task OnLoad( LoadingContext context ) => throw new SceneLoadException( "Can't load this anywhere" );
}

/// <summary>
/// The host changing scene: clients follow it, a target that isn't there never reaches them, and a client that
/// can't load what the host sends disconnects with the reason.
/// </summary>
[TestClass]
public class SceneChangeTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	/// <summary>
	/// Run frames until the condition holds. Clients wait for the loading screen's intro in real time, so this
	/// gives up on real time rather than frames.
	/// </summary>
	static bool RunUntil( NetSimulation sim, Func<bool> condition, float seconds = 10 )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();

		while ( timer.Elapsed.TotalSeconds < seconds )
		{
			if ( condition() )
				return true;

			sim.Step();
			System.Threading.Thread.Sleep( 1 );
		}

		return condition();
	}

	static bool HasObject( NetSimulation sim, SimPeer peer, string name )
		=> sim.As( peer, () => peer.Scene.IsValid() && peer.Scene.Directory.FindByName( name ).Any() );

	static SceneLoadOptions Options( SceneFile file )
	{
		var options = new SceneLoadOptions { ShowLoadingScreen = false };
		options.SetScene( file );
		return options;
	}

	static SceneFile MakeSceneFile( Action<Scene> build )
	{
		var scene = new Scene();

		using ( scene.Push() )
		{
			build( scene );
		}

		var file = scene.CreateSceneFile();
		scene.Destroy();
		return file;
	}

	/// <summary>
	/// Clients follow the host's scene change, named like the host's scene - after the scene file it changed to.
	/// </summary>
	[TestMethod]
	public void ClientsFollowSceneChange()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var file = sim.As( sim.Host, () =>
		{
			var sceneFile = MakeSceneFile( scene => scene.CreateObject().Name = "Changed To" );
			sceneFile.RegisterWeakResourceId( "scene_change_followed.scene" );
			return sceneFile;
		} );

		Assert.IsTrue( sim.As( sim.Host, () => Game.ChangeScene( Options( file ) ) ) );
		Assert.AreEqual( "scene_change_followed", sim.As( sim.Host, () => sim.Host.Scene.Name ) );

		Assert.IsTrue( RunUntil( sim, () => client.IsConnected && HasObject( sim, client, "Changed To" ) ), $"{client} didn't follow the scene change" );
		Assert.AreEqual( "scene_change_followed", sim.As( client, () => client.Scene.Name ) );

		// The host only lets the client back in once it confirms it loaded the scene the host is on now
		Assert.IsTrue( RunUntil( sim, () => sim.As( sim.Host, () => sim.Host.System.Connections.All( x => x.State == Connection.ChannelState.Connected ) ) ),
			"The host didn't accept the client's new scene" );
		Assert.AreEqual( 0, sim.GameInstance.Disconnects.Count, string.Join( "; ", sim.GameInstance.Disconnects ) );

		// Weakly registered - keep it until we're done with it
		GC.KeepAlive( file );
	}

	[TestMethod]
	public void SceneSnapshotHeldForAPackageStillHoldsLaterCreates()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();
		var file = sim.As( sim.Host, () =>
		{
			var sceneFile = MakeSceneFile( scene => scene.CreateObject().Name = "In snapshot" );
			sceneFile.RegisterWeakResourceId( "scene_change_held.scene" );
			return sceneFile;
		} );

		Assert.IsTrue( sim.As( sim.Host, () => Game.ChangeScene( Options( file ) ) ) );
		Assert.IsTrue( RunUntil( sim, () => !client.Scene.IsValid() ), "Client didn't unload the previous scene" );

		// A package holds the snapshot and a create sent after the host took it.
		var package = new TaskCompletionSource();
		sim.As( client, () => client.System.HoldMessagesUntil( package.Task ) );
		Assert.IsTrue( RunUntil( sim, () => sim.Host.System.Connections.Any( c => c.State == Connection.ChannelState.Snapshot ) ) );
		sim.As( sim.Host, () => new GameObject( true, "After snapshot" ).NetworkSpawn() );
		Assert.IsTrue( RunUntil( sim, () => client.System.HeldMessageCount >= 2 ) );

		// Replaying the snapshot takes its own hold until the new scene can accept the create.
		package.SetResult();
		Assert.IsTrue( RunUntil( sim, () => HasObject( sim, client, "In snapshot" ) && !client.System.IsHoldingMessages ) );
		sim.Step();
		Assert.IsTrue( HasObject( sim, client, "After snapshot" ), "The create was lost during the scene change" );
		GC.KeepAlive( file );
	}

	/// <summary>
	/// A joining client names its scene like the host's - it doesn't load the scene itself, so it gets the name in the
	/// snapshot.
	/// </summary>
	[TestMethod]
	public void JoiningClientGetsSceneName()
	{
		using var sim = new NetSimulation();
		sim.As( sim.Host, () => sim.Host.Scene.Name = "Host Scene Name" );

		var client = sim.Join();

		Assert.AreEqual( "Host Scene Name", sim.As( client, () => client.Scene.Name ) );
	}

	/// <summary>
	/// The host checks the target exists before telling anyone - a bad target leaves clients where they are.
	/// </summary>
	[TestMethod]
	public void MissingTargetDoesntReachClients()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();
		var clientScene = client.Scene;

		var changed = sim.As( sim.Host, () =>
		{
			var options = new SceneLoadOptions { ShowLoadingScreen = false };
			options.SetScene( "scenes/scene_change_does_not_exist.scene" );
			return Game.ChangeScene( options );
		} );

		Assert.IsFalse( changed );

		// Telling a client about a scene change moves its connection off Connected until it has the new scene
		Assert.IsTrue( sim.As( sim.Host, () => sim.Host.System.Connections.All( x => x.State == Connection.ChannelState.Connected ) ) );

		sim.Run( 30 );

		Assert.AreSame( clientScene, client.Scene );
		Assert.IsTrue( sim.As( client, () => clientScene.IsValid() ) );
		Assert.IsTrue( client.IsConnected );
		Assert.AreEqual( 0, sim.GameInstance.Disconnects.Count, string.Join( "; ", sim.GameInstance.Disconnects ) );
	}

	/// <summary>
	/// A client joining into a scene it can't load disconnects with the reason.
	/// </summary>
	[TestMethod]
	public void ClientThatCantLoadOnJoinDisconnects()
	{
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "unloadable" );
			go.Components.Create<FailsToLoadOnClients>();
		} );

		var client = sim.AddClient();

		Assert.IsTrue( RunUntil( sim, () => sim.GameInstance.Disconnects.Count > 0 ), $"{client} didn't disconnect" );
		CollectionAssert.Contains( sim.GameInstance.Disconnects, $"{client}: Can't load this on clients" );
		Assert.IsFalse( client.IsConnected );
	}

	/// <summary>
	/// A client that can't load the scene the host changes to disconnects with the reason. The host carries on.
	/// </summary>
	[TestMethod]
	public void ClientThatCantLoadSceneChangeDisconnects()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var changed = sim.As( sim.Host, () =>
		{
			var file = MakeSceneFile( scene =>
			{
				var go = scene.CreateObject();
				go.Name = "unloadable";
				go.Components.Create<FailsToLoadOnClients>();
			} );

			return Game.ChangeScene( Options( file ) );
		} );

		Assert.IsTrue( changed );
		Assert.IsTrue( HasObject( sim, sim.Host, "unloadable" ) );

		Assert.IsTrue( RunUntil( sim, () => sim.GameInstance.Disconnects.Count > 0 ), $"{client} didn't disconnect" );
		CollectionAssert.AreEqual( new[] { $"{client}: Can't load this on clients" }, sim.GameInstance.Disconnects );
	}

	/// <summary>
	/// A scene change that a newer one takes over from just says it didn't change - the newer one carries on, clients
	/// follow it, and no one disconnects.
	/// </summary>
	[TestMethod]
	public void SupersededSceneChangeDoesntDisconnect()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var (older, newer) = sim.As( sim.Host, () =>
		{
			var olderFile = MakeSceneFile( scene => scene.CreateObject().Name = "Older" );
			var newerFile = MakeSceneFile( scene => scene.CreateObject().Name = "Newer" );
			return (Game.ChangeSceneAsync( Options( olderFile ) ), Game.ChangeSceneAsync( Options( newerFile ) ));
		} );

		Assert.IsTrue( RunUntil( sim, () => older.IsCompleted && newer.IsCompleted ), "The scene changes never finished" );
		Assert.IsFalse( older.Result );
		Assert.IsTrue( newer.Result );

		Assert.IsTrue( RunUntil( sim, () => client.IsConnected && HasObject( sim, client, "Newer" ) ), $"{client} didn't follow the newer scene change" );
		Assert.AreEqual( 0, sim.GameInstance.Disconnects.Count, string.Join( "; ", sim.GameInstance.Disconnects ) );
	}

	/// <summary>
	/// A host that can't load the scene it changed to leaves with the reason. ChangeSceneAsync says it didn't change;
	/// ChangeScene returns once the scene is built, so it says it did.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void HostThatCantLoadSceneChangeDisconnects( bool async )
	{
		using var sim = new NetSimulation();
		sim.Join();

		var changing = sim.As( sim.Host, () =>
		{
			var file = MakeSceneFile( scene => scene.CreateObject().Components.Create<FailsToLoadEverywhere>() );
			return async ? Game.ChangeSceneAsync( Options( file ) ) : Task.FromResult( Game.ChangeScene( Options( file ) ) );
		} );

		Assert.IsTrue( RunUntil( sim, () => changing.IsCompleted && sim.GameInstance.Disconnects.Count > 0 ), "The host didn't disconnect" );
		Assert.AreEqual( !async, changing.Result );
		Assert.IsTrue( sim.GameInstance.Disconnects.Any( x => x.EndsWith( ": Can't load this anywhere" ) ),
			string.Join( "; ", sim.GameInstance.Disconnects ) );
	}
}
