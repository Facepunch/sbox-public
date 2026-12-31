using System.Text;
using System.Text.Json.Nodes;
using Sandbox.Network;

namespace NetSim;

/// <summary>
/// Destroying a hierarchy recurses, so one deep enough takes the host down. A client can't make one.
/// </summary>
[TestClass]
public class NestingLimitTests
{
	const int Limit = GameObject.MaxClientDepth;

	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	static int Deepest( SimPeer peer )
	{
		var deepest = 0;

		foreach ( var go in peer.Scene.GetAllObjects( false ) )
		{
			var depth = 0;
			for ( var x = go; x is not null and not Scene; x = x.Parent ) depth++;
			deepest = Math.Max( deepest, depth );
		}

		return deepest;
	}

	static GameObject Networked( string name, GameObject parent = null )
	{
		var go = new GameObject( parent, true, name );
		go.NetworkSpawn();
		return go;
	}

	// Ours checks before it does it, so these are what one that doesn't would send
	static void Parent( GameObject child, GameObject parent )
	{
		child.SetParentFromNetwork( parent, true );
		typeof( GameObject ).GetMethod( "Msg_SetParent", global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.NonPublic ).Invoke( child, [parent.Id, true] );
	}

	static GameObject Spawn( GameObject parent )
	{
		// Sent once the batch ends
		using var batch = SceneNetworkSystem.Instance.NetworkSpawnBatch();
		var go = Networked( "link" );
		go.SetParentFromNetwork( parent );
		return go;
	}

	// Each under the one before it
	static List<GameObject> Chain( int length )
	{
		var chain = new List<GameObject>();

		for ( var i = 0; i < length; i++ )
		{
			chain.Add( Networked( $"link {i}" ) );
			if ( i > 0 ) Parent( chain[i], chain[i - 1] );
		}

		return chain;
	}

	static bool IsOn( NetSimulation sim, SimPeer peer, Guid id ) => sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( id ).IsValid() );

	[TestMethod]
	public void ClientParentingOneUnderAnotherStopsAtTheLimit()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();
		var other = sim.Join();

		var chain = sim.As( client, () => Chain( Limit + 50 ).Select( x => x.Id ).ToArray() );
		sim.RunSeconds( 1 );

		Assert.AreEqual( Limit, Deepest( sim.Host ) );
		Assert.AreEqual( Limit, Deepest( other ) );

		// They're all there, only not where they were put
		Assert.IsTrue( chain.All( x => IsOn( sim, sim.Host, x ) ) );

		sim.As( client, () => Game.ActiveScene.Directory.FindByGuid( chain[0] ).Destroy() );
		sim.RunSeconds( 1 );

		Assert.IsFalse( IsOn( sim, sim.Host, chain[0] ) );
		Assert.IsFalse( IsOn( sim, sim.Host, chain[Limit - 1] ) );
	}

	/// <summary>
	/// Neither is too deep, one under the other is.
	/// </summary>
	[TestMethod]
	public void ClientMovingAChainUnderAnotherIsRefused()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var (top, bottom) = sim.As( client, () => (Chain( Limit - 50 ), Chain( 51 )) );
		sim.RunSeconds( 1 );
		Assert.AreEqual( Limit - 50, Deepest( sim.Host ) );

		sim.As( client, () => Parent( bottom[0], top[^1] ) );
		sim.RunSeconds( 0.5f );
		Assert.AreEqual( Limit - 50, Deepest( sim.Host ) );

		// One less fits
		sim.As( client, () => Parent( bottom[1], top[^1] ) );
		sim.RunSeconds( 0.5f );
		Assert.AreEqual( Limit, Deepest( sim.Host ) );
	}

	[TestMethod]
	public void ClientSpawningOneUnderAnotherStopsAtTheLimit()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		sim.As( client, () =>
		{
			GameObject last = null;
			for ( var i = 0; i < Limit + 50; i++ ) last = Spawn( last );
		} );
		sim.RunSeconds( 1 );

		Assert.AreEqual( Limit, Deepest( sim.Host ) );
	}

	// A branch of one networked object, each part sent as it's added
	static List<GameObject> Branch( GameObject root, int length )
	{
		var branch = new List<GameObject> { root };

		for ( var i = 0; i < length; i++ )
		{
			branch.Add( new GameObject( branch[^1], true, "part" ) );
			root.Network.Refresh( branch[^1] );
		}

		return branch;
	}

	[TestMethod]
	public void ClientRefreshingStopsAtTheLimit()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		sim.As( client, () => { Branch( Networked( "root" ), Limit + 50 ); } );
		sim.RunSeconds( 1 );

		Assert.AreEqual( Limit, Deepest( sim.Host ) );
	}

	[TestMethod]
	public void ClientRefreshMovingAPartStopsAtTheLimit()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var (root, a, b) = sim.As( client, () => { var go = Networked( "root" ); return (go, Branch( go, Limit / 2 + 10 ), Branch( go, Limit / 2 + 10 )); } );
		sim.RunSeconds( 1 );
		Assert.AreEqual( a.Count, Deepest( sim.Host ) );

		sim.As( client, () =>
		{
			b[1].SetParent( a[^1] );
			root.Network.Refresh( b[1] );
		} );
		sim.RunSeconds( 0.5f );

		Assert.IsTrue( Deepest( client ) > Limit );
		Assert.AreEqual( a.Count, Deepest( sim.Host ) );
	}

	/// <summary>
	/// We never send the children of a part, but the host reads them. One message can only nest so far, each can start
	/// where the last ended.
	/// </summary>
	[TestMethod]
	public void ClientRefreshWithChildrenStopsAtTheLimit()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var (root, a, b) = sim.As( client, () => { var go = Networked( "root" ); return (go, Branch( go, Limit / 2 + 10 ), Branch( go, Limit / 2 + 10 )); } );
		sim.RunSeconds( 1 );

		// The top of one branch under the end of the other, and two next to it that fit
		var (beside, after) = (sim.NewId(), sim.NewId());
		Refresh( sim, client, root, a[^1], Part( a[^1].Id, Part( b[1].Id ), Part( beside ), Part( after ) ) );
		Assert.AreEqual( a.Count + 1, Deepest( sim.Host ) );
		Assert.AreEqual( root.Id, sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( b[1].Id ).Parent.Id ) );
		CollectionAssert.AreEqual( new[] { beside, after }, sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( a[^1].Id ).Children.Select( x => x.Id ).ToArray() ) );

		// New ones, from where the last message ended
		var (last, parent) = (beside, a[^1].Id);
		for ( var i = 0; i < 10; i++ )
		{
			var ids = Enumerable.Range( 0, 20 ).Select( _ => sim.NewId() ).ToArray();
			var parts = ids.Reverse().Aggregate( (JsonObject)null, ( child, id ) => child is null ? Part( id ) : Part( id, child ) );
			Refresh( sim, client, root, parent, Part( last, parts ) );
			(last, parent) = (ids[^1], ids[^2]);
		}

		Assert.AreEqual( Limit, Deepest( sim.Host ) );
	}

	static JsonObject Part( Guid id, params JsonObject[] children )
	{
		var part = new JsonObject { [GameObject.JsonKeys.Id] = id, [GameObject.JsonKeys.Name] = "part", [GameObject.JsonKeys.Enabled] = true };
		if ( children.Length > 0 ) part[GameObject.JsonKeys.Children] = new JsonArray( children );
		return part;
	}

	static void Refresh( NetSimulation sim, SimPeer client, GameObject root, GameObject part, JsonObject json ) => Refresh( sim, client, root, part.Parent.Id, json );

	static void Refresh( NetSimulation sim, SimPeer client, GameObject root, Guid parent, JsonObject json )
	{
		sim.As( client, () =>
		{
			var whole = root._net.GetRefreshMessage();
			SceneNetworkSystem.Instance.Broadcast( new ObjectRefreshDescendantMsg
			{
				GameObjectId = root.Id,
				ParentId = parent,
				JsonData = Encoding.UTF8.GetBytes( json.ToJsonString() ),
				TableData = whole.TableData,
				Snapshot = whole.Snapshot
			} );
		} );

		sim.RunSeconds( 0.2f );
	}

	/// <summary>
	/// The host refuses it, and we'd be the only one with it there.
	/// </summary>
	[TestMethod]
	public void ClientDoesNotDoWhatTheHostRefuses()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		sim.As( client, () =>
		{
			GameObject last = null;

			for ( var i = 0; i < Limit + 5; i++ )
			{
				var go = Networked( $"link {i}" );
				if ( last is not null ) go.SetParent( last );
				Assert.AreEqual( i < Limit ? last ?? go.Scene : go.Scene, go.Parent );
				if ( i < Limit ) last = go;
			}

			Assert.IsFalse( new GameObject( last, true, "too deep" ).NetworkSpawn() );
		} );
		sim.RunSeconds( 1 );

		Assert.AreEqual( Limit, Deepest( sim.Host ) );
	}

	[TestMethod]
	public void HostCanNestAsDeepAsItLikes()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		sim.As( sim.Host, () => { Chain( Limit + 50 ); } );
		sim.RunSeconds( 1 );

		Assert.AreEqual( Limit + 50, Deepest( client ) );

		// And whoever joins later gets it
		var late = sim.Join();
		sim.RunSeconds( 1 );
		Assert.AreEqual( Limit + 50, Deepest( late ) );
	}
}
