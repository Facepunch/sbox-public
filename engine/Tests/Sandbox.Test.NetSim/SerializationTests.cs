using System.Text.Json.Nodes;

namespace NetSim;

/// <summary>
/// What create messages and refreshes carry ends up the same on every peer, for prefab instances with many
/// components and for struct sync values.
/// </summary>
[TestClass]
public class SerializationTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	static void AssertSame( NetSimulation sim, Guid id )
	{
		var expected = sim.As( sim.Host, () => SerializationScene.Snapshot( sim.Host.Scene.Directory.FindByGuid( id ) ) );

		foreach ( var client in sim.Clients )
		{
			var actual = sim.As( client, () => client.Scene.Directory.FindByGuid( id ) is { } go ? SerializationScene.Snapshot( go ) : null );
			Assert.IsNotNull( actual, $"{client} doesn't have {id}" );

			if ( FirstDifference( expected, actual, "" ) is { } difference )
				Assert.Fail( $"{client} differs from the host at {difference}" );
		}
	}

	static string FirstDifference( JsonNode a, JsonNode b, string path )
	{
		if ( a is JsonObject oa && b is JsonObject ob )
		{
			foreach ( var (key, value) in oa )
			{
				if ( !ob.TryGetPropertyValue( key, out var other ) )
					return $"{path}.{key}: missing, host has {value?.ToJsonString()}";

				if ( FirstDifference( value, other, $"{path}.{key}" ) is { } d )
					return d;
			}

			foreach ( var (key, value) in ob )
			{
				if ( !oa.ContainsKey( key ) )
					return $"{path}.{key}: extra {value?.ToJsonString()}";
			}

			return null;
		}

		if ( a is JsonArray aa && b is JsonArray ab )
		{
			if ( aa.Count != ab.Count )
				return $"{path}: {aa.Count} entries, host has {ab.Count}";

			for ( var i = 0; i < aa.Count; i++ )
			{
				var name = (aa[i] as JsonObject)?["Name"] ?? (aa[i] as JsonObject)?["__type"];
				if ( FirstDifference( aa[i], ab[i], $"{path}[{i}{(name is null ? "" : $" {name}")}]" ) is { } d )
					return d;
			}

			return null;
		}

		return JsonNode.DeepEquals( a, b ) ? null : $"{path}: {b?.ToJsonString()}, host has {a?.ToJsonString()}";
	}

	// The writer alone, without the node fallback NetworkJson.Serialize has when it throws
	static string Written( GameObject go, GameObject.SerializeOptions options )
	{
		if ( !options.ShouldSave( go ) ) return null;
		var writers = new NetworkJson.Writers();
		writers.Begin();
		go.WriteNetworkJson( writers, options );
		return System.Text.Encoding.UTF8.GetString( writers.End() );
	}

	static string Written( Component component, GameObject.SerializeOptions options )
	{
		var writers = new NetworkJson.Writers();
		writers.Begin();
		return component.WriteNetworkJson( writers, options ) ? System.Text.Encoding.UTF8.GetString( writers.End() ) : null;
	}

	/// <summary>
	/// The written network JSON is exactly the text the node tree gives.
	/// </summary>
	[TestMethod]
	public void NetworkJsonMatchesNodes()
	{
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var player = SerializationScene.SpawnPlayer( new Vector3( 1.5f, -2.25f, 1e6f ) );
			player.WorldRotation = Rotation.From( 10, 20, 30 );
			player.WorldScale = new Vector3( 0.1f, 2, 3 );
			player.Tags.Add( "a", "b" );

			var stats = player.Components.Get<SimStats>();
			stats.DisplayName = "quotes \" and <tags> & unicode é ✓";
			stats.Bio = null;
			stats.Armor = float.NaN;
			stats.Target = player.Children[0];
			stats.Badges = new List<string> { null, "", "\n\t" };
			player.Components.Get<SimInventory>().ActiveWeapon = player.Components.Get<SimMovement>();
			player.Components.Create<SimProp>().Flags |= ComponentFlags.NotNetworked;
			player.Components.Create<SimFire>( false );

			var prop = new GameObject( true, "prop" );
			prop.Components.Create<SimProp>();
			prop.NetworkSpawn( null );
			var fire = SerializationScene.Ignite( prop );

			var hidden = new GameObject( player, true, "not networked" );
			hidden.Flags |= GameObjectFlags.NotNetworked;
			var child = new GameObject( player, true, "own network object" );
			child.NetworkMode = NetworkMode.Object;

			var options = new[]
			{
				SerializationScene.CreateOptions,
				new GameObject.SerializeOptions { SingleNetworkObject = true },
				new GameObject.SerializeOptions { SingleNetworkObject = true, SkipNulls = true, IgnoreChildren = true },
				new GameObject.SerializeOptions { SingleNetworkObject = true, SkipNulls = true, IncludeLocalObjects = true },
				new GameObject.SerializeOptions { SceneForNetwork = true }
			};

			foreach ( var o in options )
			{
				foreach ( var go in new[] { player, prop, fire, player.Children[0], hidden } )
				{
					Assert.AreEqual( go.Serialize( o )?.ToJsonString(), Written( go, o ), $"{go}" );

					foreach ( var component in go.Components.GetAll() )
						Assert.AreEqual( component.Serialize( o )?.ToJsonString(), Written( component, o ), $"{component}" );
				}
			}
		} );
	}

	/// <summary>
	/// A join snapshot's scene, written, is exactly the text the scene's node tree gives.
	/// </summary>
	[TestMethod]
	public void SceneJsonMatchesNodes()
	{
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var scene = sim.Host.Scene;
			SerializationScene.SpawnPlayer( new Vector3( 1, 2, 3 ) );

			var prop = new GameObject( true, "prop" );
			prop.Components.Create<SimProp>();
			prop.NetworkSpawn( null );

			for ( var i = 0; i < 3; i++ )
			{
				var entity = new GameObject( true, $"map entity {i} \"quoted\"" );
				entity.WorldPosition = new Vector3( i * 100.25f, -i, 0.5f );
				entity.Tags.Add( "map" );
				// No renderers: NetSim runs headless on Linux, where loading a model crashes
				var stats = entity.Components.Create<SimStats>();
				stats.DisplayName = $"entity {i}";
				stats.Armor = i * 0.5f;
				new GameObject( entity, true, "child" ).Components.Create<SimProp>().Tint = new Color( 0.25f, 0.5f, i );
			}

			new GameObject( true, "local" ) { NetworkMode = NetworkMode.Never };
			new GameObject( true, "not networked" ).Flags |= GameObjectFlags.NotNetworked;

			foreach ( var options in new[]
			{
				new GameObject.SerializeOptions { SceneForNetwork = true, SkipNulls = true },
				new GameObject.SerializeOptions { SceneForNetwork = true, SkipNulls = true, IncludeLocalObjects = true },
			} )
			{
				var writers = new NetworkJson.Writers();
				writers.Begin();
				scene.WriteNetworkJsonScene( writers, options );

				Assert.AreEqual( scene.Serialize( options ).ToJsonString(), System.Text.Encoding.UTF8.GetString( writers.End() ) );
			}
		} );
	}

	[TestMethod]
	public void PlayerPrefabCreate()
	{
		using var sim = new NetSimulation();
		sim.Join();

		var id = sim.As( sim.Host, () => SerializationScene.SpawnPlayer( new Vector3( 10, 20, 30 ) ).Id );
		sim.RunSeconds( 0.5f );
		AssertSame( sim, id );

		sim.Join();
		sim.RunSeconds( 0.5f );
		AssertSame( sim, id );
	}

	[TestMethod]
	public void FullRefresh()
	{
		using var sim = new NetSimulation();
		sim.Join();

		var id = sim.As( sim.Host, () => SerializationScene.SpawnPlayer( Vector3.Zero ).Id );
		sim.RunSeconds( 0.5f );

		sim.As( sim.Host, () =>
		{
			var go = sim.Host.Scene.Directory.FindByGuid( id );
			var stats = go.Components.Get<SimStats>();
			stats.DisplayName = "renamed";
			stats.Kills = 12;
			stats.Armor = 50;
			stats.Badges.Add( "third" );
			stats.Target = go.Children[0];
			go.Components.Get<SimInventory>().ActiveWeapon = go.Components.Get<SimMovement>();
			go.Components.Get<SimCosmetics>().Destroy();
			new GameObject( go, true, "added" ).Components.Create<SimFire>();
			go.Network.Refresh();
		} );

		sim.RunSeconds( 0.5f );
		AssertSame( sim, id );

		sim.Join();
		sim.RunSeconds( 0.5f );
		AssertSame( sim, id );
	}

	[TestMethod]
	public void ComponentRefresh()
	{
		using var sim = new NetSimulation();
		sim.Join();

		var id = sim.As( sim.Host, () => SerializationScene.SpawnPlayer( Vector3.Zero ).Id );
		sim.RunSeconds( 0.5f );

		sim.As( sim.Host, () =>
		{
			var go = sim.Host.Scene.Directory.FindByGuid( id );
			var inventory = go.Components.Get<SimInventory>();
			inventory.Items = new List<string> { "rocket" };
			inventory.Ammo["rocket"] = 3;
			inventory.ActiveWeapon = null;
			go.Network.Refresh( inventory );

			var stats = go.Components.Create<SimStats>();
			stats.DisplayName = "second";
			go.Network.Refresh( stats );
		} );

		sim.RunSeconds( 0.5f );
		AssertSame( sim, id );
	}

	[TestMethod]
	public void BurningPropRefresh()
	{
		using var sim = new NetSimulation();
		sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "prop" );
			go.Components.Create<SimProp>();
			go.NetworkSpawn( null );
			return go.Id;
		} );

		sim.RunSeconds( 0.5f );

		var fireId = sim.As( sim.Host, () => SerializationScene.Ignite( sim.Host.Scene.Directory.FindByGuid( id ) ).Id );
		sim.Run( 3 );
		AssertSame( sim, id );

		var client = sim.Clients[0];
		var fire = sim.As( client, () => client.Scene.Directory.FindByGuid( fireId ) );
		Assert.IsNotNull( fire );
		Assert.IsTrue( sim.As( client, () => fire.Components.GetAll<ParticleEffect>( FindMode.EverythingInSelfAndDescendants ).Count() ) > 0 );

		sim.Join();
		sim.Run( 3 );
		AssertSame( sim, id );
	}

	static SimGrabber Grabber( NetSimulation sim, SimPeer peer, Guid id ) => sim.As( peer, () => peer.Scene.Directory.FindByGuid( id ).Components.Get<SimGrabber>() );

	[TestMethod]
	public void StructSyncEveryField()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { Loss = 0.2f } } );
		var a = sim.Join();

		var (id, targetId) = sim.As( sim.Host, () =>
		{
			var target = new GameObject( true, "target" );
			target.NetworkSpawn( null );
			var go = SerializationScene.SpawnPlayer( Vector3.Zero );
			return (go.Id, target.Id);
		} );

		sim.RunSeconds( 0.5f );

		var plain = new SimPlainState { Position = new Vector3( 1, 2, 3 ), Count = 1, Name = "one" };
		sim.As( sim.Host, () => Grabber( sim, sim.Host, id ).Plain = plain );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 1, Grabber( sim, a, id ).Plain.Count );

		// Only fields after the first change
		sim.As( sim.Host, () => Grabber( sim, sim.Host, id ).Plain = plain with { Count = 2 } );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 2, Grabber( sim, a, id ).Plain.Count );

		sim.As( sim.Host, () => Grabber( sim, sim.Host, id ).Plain = plain with { Count = 2, Name = "two" } );
		sim.RunSeconds( 1 );
		Assert.AreEqual( "two", Grabber( sim, a, id ).Plain.Name );

		sim.As( sim.Host, () => Grabber( sim, sim.Host, id ).Grab = new SimGrabState
		{
			Active = true,
			GameObject = sim.Host.Scene.Directory.FindByGuid( targetId ),
			LocalOffset = new Vector3( 4, 5, 6 ),
			GrabOffset = Rotation.FromYaw( 90 ),
			GrabDistance = 64
		} );

		sim.RunSeconds( 1 );

		var b = sim.Join();
		sim.RunSeconds( 1 );

		foreach ( var client in new[] { a, b } )
		{
			var grab = Grabber( sim, client, id ).Grab;
			Assert.IsTrue( grab.Active, $"{client}" );
			Assert.AreEqual( targetId, sim.As( client, () => grab.GameObject?.Id ), $"{client}" );
			Assert.AreEqual( new Vector3( 4, 5, 6 ), grab.LocalOffset, $"{client}" );
			Assert.AreEqual( 64, grab.GrabDistance, $"{client}" );

			var p = Grabber( sim, client, id ).Plain;
			Assert.AreEqual( new Vector3( 1, 2, 3 ), p.Position, $"{client}" );
			Assert.AreEqual( 2, p.Count, $"{client}" );
			Assert.AreEqual( "two", p.Name, $"{client}" );
		}
	}

	[TestMethod]
	public void StructListSyncEveryField()
	{
		using var sim = new NetSimulation();
		var a = sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "points" );
			go.Components.Create<SimPointList>();
			go.NetworkSpawn( null );
			return go.Id;
		} );

		SimPointList Points( SimPeer peer ) => sim.As( peer, () => peer.Scene.Directory.FindByGuid( id ).Components.Get<SimPointList>() );

		sim.RunSeconds( 0.5f );
		sim.As( sim.Host, () => Points( sim.Host ).Points.Add( new SimPlainState { Position = Vector3.One, Count = 1, Name = "one" } ) );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 1, Points( a ).Points.Single().Count );

		// Change fields after the first, in place
		sim.As( sim.Host, () => { var list = Points( sim.Host ).Points; list[0] = list[0] with { Count = 2 }; } );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 2, Points( a ).Points.Single().Count );

		sim.As( sim.Host, () => { var list = Points( sim.Host ).Points; list[0] = list[0] with { Name = "two" }; } );
		sim.RunSeconds( 1 );
		Assert.AreEqual( "two", Points( a ).Points.Single().Name );

		var b = sim.Join();
		sim.RunSeconds( 1 );
		Assert.AreEqual( 2, Points( b ).Points.Single().Count );
		Assert.AreEqual( "two", Points( b ).Points.Single().Name );
	}

	[TestMethod]
	public void ClientOwnedStructSync()
	{
		using var sim = new NetSimulation();
		var a = sim.Join();
		var b = sim.Join();

		var id = sim.As( a, () => SerializationScene.SpawnPlayer( Vector3.Zero ).Id );
		sim.RunSeconds( 0.5f );

		for ( var i = 1; i <= 5; i++ )
		{
			var count = i;
			sim.As( a, () => Grabber( sim, a, id ).Plain = new SimPlainState { Position = Vector3.One, Count = count, Name = "a" } );
			sim.Run( 2 );
		}

		sim.RunSeconds( 0.5f );

		foreach ( var peer in new[] { sim.Host, b } )
			Assert.AreEqual( 5, Grabber( sim, peer, id ).Plain.Count, $"{peer}" );
	}

	public abstract class GenericHolder<T> : Component
	{
		[Sync] public T Value { get; set; }

		public abstract class Nested : Component
		{
			[Sync] public T Value { get; set; }
		}
	}

	public sealed class IntHolder : GenericHolder<int>;
	public sealed class NestedIntHolder : GenericHolder<int>.Nested;

	[TestMethod]
	public void GenericSyncChangesAfterSpawn()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "generic" );
			go.Components.Create<IntHolder>();
			go.Components.Create<NestedIntHolder>();
			go.NetworkSpawn();
			return go.Id;
		} );
		sim.RunSeconds( 1 );

		Set( sim.Host, 2, 3 );
		sim.RunSeconds( 1 );
		Assert.AreEqual( (2, 3), Get( client ) );

		// Only the controller may write
		Set( client, 4, 5 );
		Assert.AreEqual( (2, 3), Get( client ) );

		GameObject Find( SimPeer peer ) => peer.Scene.Directory.FindByGuid( id );

		void Set( SimPeer peer, int value, int nested ) => sim.As( peer, () =>
		{
			Find( peer ).GetComponent<IntHolder>().Value = value;
			Find( peer ).GetComponent<NestedIntHolder>().Value = nested;
		} );

		(int, int) Get( SimPeer peer ) => sim.As( peer, () =>
			(Find( peer ).GetComponent<IntHolder>().Value, Find( peer ).GetComponent<NestedIntHolder>().Value) );
	}

	public sealed class ListHolder : Component
	{
		[Sync] public NetList<int> Items { get; set; } = new();
	}

	/// <summary>
	/// A component flagged not networked stays the peer's own when the host refreshes the object: a client can still
	/// change what it holds, as nothing about it is sent or taken from the host.
	/// </summary>
	[TestMethod]
	public void NotNetworkedComponentsStayLocalThroughARefresh()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "networked" );
			go.Components.Create<SimProp>();
			go.NetworkSpawn( null );
			return go.Id;
		} );
		sim.RunSeconds( 0.5f );

		var list = sim.As( client, () =>
		{
			var local = client.Scene.Directory.FindByGuid( id ).Components.Create<ListHolder>( false );
			local.Flags |= ComponentFlags.NotNetworked;
			local.Enabled = true;
			local.Items.Add( 1 );
			return local;
		} );

		sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Network.Refresh() );
		sim.RunSeconds( 0.5f );

		sim.As( client, () => list.Items.Add( 2 ) );
		Assert.AreEqual( 2, sim.As( client, () => list.Items.Count ), "the client still writes its own list" );
	}

	/// <summary>
	/// A list keeps no history of its changes before it's networked, yet clients get it exactly, and the changes
	/// after it's networked too.
	/// </summary>
	[TestMethod]
	public void ListsEditedBeforeTheyAreNetworkedArriveExactly()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var (id, holder) = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "lists" );
			var holder = go.Components.Create<ListHolder>();
			holder.Items.Add( 1 );
			holder.Items.Add( 2 );
			holder.Items.Remove( 1 );
			holder.Items.Add( 3 );
			holder.Items.Insert( 0, 9 );
			holder.Items[1] = 7;
			go.NetworkSpawn( null );
			return (go.Id, holder);
		} );
		sim.RunSeconds( 0.5f );

		int[] Theirs() => sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<ListHolder>().Items.ToArray() );
		CollectionAssert.AreEqual( new[] { 9, 7, 3 }, Theirs(), "as it was when it was networked" );

		sim.As( sim.Host, () =>
		{
			holder.Items.Add( 4 );
			holder.Items.RemoveAt( 0 );
		} );
		sim.RunSeconds( 0.5f );
		CollectionAssert.AreEqual( new[] { 7, 3, 4 }, Theirs(), "and the changes after" );
	}
}
