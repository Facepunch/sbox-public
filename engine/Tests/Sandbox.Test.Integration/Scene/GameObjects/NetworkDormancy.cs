using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Sandbox.Internal;
using Sandbox.Network;

namespace SceneTests.GameObjects;

using static GlobalGameNamespace;

[TestClass]
public class NetworkDormancyTest
{
	private const float StartTime = 1000f;
	private TypeLibrary _oldTypeLibrary;
	private float _oldTimeNow;
	private double _oldTimeNowDouble;
	private double? _oldRealTime;
	private Scene _scene;
	private IDisposable _scope;
	private ClientAndHost _peers;
	private MapInstance _map;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );

		_oldTimeNow = Time.Now;
		_oldTimeNowDouble = Time.NowDouble;
		_oldRealTime = RealTime.SimulatedNow;
		SetTime( StartTime );

		_scene = new Scene();
		_scope = _scene.Push();

		_peers = new ClientAndHost( TypeLibrary );
		_peers.BecomeHost();
	}

	[TestCleanup]
	public void TestCleanup()
	{
		_map?.UnloadMap();
		_peers.Dispose();
		_scope.Dispose();

		Game.TypeLibrary = _oldTypeLibrary;
		Time.Now = _oldTimeNow;
		Time.NowDouble = _oldTimeNowDouble;
		RealTime.SimulatedNow = _oldRealTime;
	}

	[TestMethod]
	[DataRow( "Transform" )]
	[DataRow( "Nested" )]
	[DataRow( "Enabled" )]
	[DataRow( "Parent" )]
	[DataRow( "NetList" )]
	[DataRow( "NetDictionary" )]
	public void ReplicatedChangesWakeImmediatelyAndRestartGrace( string change )
	{
		var parent = new GameObject();
		parent.NetworkSpawn();

		var go = change == "Nested" ? new GameObject( parent ) : new GameObject();
		var containers = go.Components.Create<DormancyTestComponent>();
		containers.SyncList = new NetList<int>();
		containers.SyncDictionary = new NetDictionary<int, int>();
		go.NetworkSpawn();

		Settle();
		Assert.IsFalse( go._net.IsDirty );

		var now = Time.NowDouble;

		for ( var step = 1; step <= 2; step++ )
		{
			if ( step == 2 )
			{
				SetGameTime( now + 0.75 );
				UpdateScene();

				Assert.IsTrue( go._net.IsDirty, "Acknowledgement must not end the awake grace" );
			}

			if ( change is "Transform" or "Nested" )
				go.LocalPosition = Vector3.Up * 128f * step;
			else if ( change == "Enabled" )
				go.Enabled = step == 2;
			else if ( change == "Parent" )
				go.Parent = step == 1 ? parent : null;
			else if ( change == "NetList" )
				containers.SyncList.Add( step );
			else if ( change == "NetDictionary" )
				containers.SyncDictionary[step] = step;

			_peers.Client.Messages.Clear();
			UpdateScene();

			Assert.IsTrue( change is "NetList" or "NetDictionary"
				? _peers.Client.Messages.Any( x => x.Payload is ObjectNetworkTableMsg )
				: ClusterCount( _peers.Client ) > 0, $"{change} change {step} must send immediately" );
			Assert.IsTrue( go._net.IsDirty, "A change must stay scheduled until acknowledged" );

			if ( change == "Nested" )
				Assert.IsFalse( parent._net.IsDirty, "The child must own its snapshot" );

			Acknowledge( _peers.Client );
			UpdateScene();

			Assert.IsTrue( go._net.IsFullyUpdated );
		}

		SetGameTime( now + 1.25 );
		UpdateScene();

		Assert.IsTrue( go._net.IsDirty, "The latest change must restart the grace period" );

		RealTime.SimulatedNow = RealTime.NowDouble + 10;
		UpdateScene();

		Assert.IsTrue( go._net.IsDirty, "The grace period runs on game time, so frozen game time keeps it awake" );

		SetGameTime( now + 1.8 );
		UpdateScene();

		Assert.IsFalse( go._net.IsDirty, "Must sleep after a second of game time without changes" );

		for ( var i = 0; i < 3; i++ )
			UpdateScene();

		Assert.AreEqual( 0, ClusterCount( _peers.Client ), "Idle objects must not resend acknowledged state" );
	}

	[TestMethod]
	[DataRow( typeof( int ) )]
	[DataRow( typeof( List<int> ) )]
	[DataRow( typeof( Dictionary<int, int> ) )]
	[DataRow( typeof( int[] ) )]
	public void PolledEntriesNeverSleep( Type type )
	{
		var go = new GameObject();
		go.NetworkSpawn();

		// Only the scalar is an explicit query; collections must be classified as polled on their own.
		object value = type.IsArray ? Array.CreateInstance( type.GetElementType(), 1 ) : Activator.CreateInstance( type );
		RegisterQuery( go, type, () => value, needsQuery: type == typeof( int ) );

		for ( var i = 0; i < 3; i++ )
		{
			SetGameTime( Time.NowDouble + 2 );
			UpdateScene();
			Acknowledge( _peers.Client );
		}

		Assert.IsTrue( go._net.IsDirty, "Entries that can't report their own changes must keep the object awake" );
		Assert.IsFalse( go._net.IsDeltaDormant );

		if ( value is List<int> list )
			list.Add( 1 );
		else if ( value is Dictionary<int, int> dictionary )
			dictionary[1] = 1;
		else if ( value is int[] array )
			array[0] = 1;
		else
			value = 1;

		_peers.Client.Messages.Clear();
		UpdateScene();

		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "An unreported change must still be sent" );
	}

	[TestMethod]
	public void ClientProxyWithPolledEntriesLeavesTheDirtyList()
	{
		_peers.BecomeClient();

		var go = new GameObject();
		go.Components.Create<PolledTestComponent>();
		go.NetworkSpawn( _peers.Host );
		Assert.IsTrue( go._net.IsProxy );
		Assert.IsTrue( go._net.IsDirty, "Precondition: spawning schedules the proxy" );

		for ( var i = 0; i < 3; i++ )
			UpdateScene();

		Assert.IsFalse( go._net.IsDirty, "A proxy we never send must not stay scheduled because of polled entries" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HostPollsOnlyEntriesItControls( bool fromHost )
	{
		var go = new GameObject();
		if ( fromHost )
			go.Components.Create<HostPolledTestComponent>();
		else
			go.Components.Create<PolledTestComponent>();

		go.NetworkSpawn( _peers.Client );
		Assert.IsTrue( go._net.IsProxy );

		Settle();

		Assert.AreEqual( fromHost, go._net.IsDirty, "Only polled entries the host controls should keep it polling" );
	}

	/// <summary>
	/// A custom culler saying hidden takes effect on the next tick, not after the cull delay (issue #10982).
	/// </summary>
	[TestMethod]
	public void CustomVisibilityHidesWithoutCullDelay()
	{
		var go = new GameObject();
		var visibility = go.Components.Create<VisibilityController>();
		visibility.Visible = true;
		go.NetworkSpawn();
		go.Network.AlwaysTransmit = false;
		Settle();

		IDeltaSnapshot net = go._net;
		Assert.IsTrue( net.ShouldTransmit( _peers.Client ), "Precondition: visible to the client" );

		visibility.Visible = false;
		UpdateScene();

		Assert.IsFalse( net.ShouldTransmit( _peers.Client ), "A custom culler hiding the object must cull it without waiting for the cull delay" );
	}

	/// <summary>
	/// Always transmitting for a while shows a hidden object, and it's hidden again as soon as that ends.
	/// </summary>
	[TestMethod]
	public void HiddenObjectIsHiddenAgainAfterAlwaysTransmit()
	{
		var go = new GameObject();
		var visibility = go.Components.Create<VisibilityController>();
		visibility.Visible = true;
		go.NetworkSpawn();
		go.Network.AlwaysTransmit = false;
		Settle();

		IDeltaSnapshot net = go._net;
		visibility.Visible = false;
		UpdateScene();
		Assert.IsFalse( net.ShouldTransmit( _peers.Client ), "Precondition: hidden from the client" );

		go.Network.AlwaysTransmit = true;
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( _peers.Client ), "Precondition: always transmitting shows it" );

		go.Network.AlwaysTransmit = false;
		_peers.Client.Messages.Clear();
		UpdateScene();

		Assert.IsFalse( net.ShouldTransmit( _peers.Client ), "Still hidden by its culler, it must be culled again" );

		var cullStates = new List<bool>();
		_peers.Client.ProcessMessages( InternalMessageType.SetCullState, reader =>
		{
			Assert.AreEqual( go.Id, reader.Read<Guid>() );
			cullStates.Add( reader.Read<bool>() );
		} );
		CollectionAssert.AreEqual( new[] { true }, cullStates, "The client must be told to hide it again" );
	}

	/// <summary>
	/// Only a custom culler skips the cull delay, an object culled by its bounds still waits it out.
	/// </summary>
	[TestMethod]
	public void BoundsCullingWaitsForCullDelay()
	{
		LoadMapWithTwoRooms();
		var go = SpawnBoundsCulledObject();

		AssertBoundsCullingWaits( go );
	}

	/// <summary>
	/// Always transmitting for a while starts bounds culling over: it waits the whole delay again, then still culls.
	/// </summary>
	[TestMethod]
	public void BoundsCullingWaitsForCullDelayAfterAlwaysTransmit()
	{
		LoadMapWithTwoRooms();
		var go = SpawnBoundsCulledObject();
		IDeltaSnapshot net = go._net;

		_peers.Client.VisibilityOrigins = [OtherRoom];
		SetTime( Time.Now + 2.1f );
		UpdateScene();
		Assert.IsFalse( net.ShouldTransmit( _peers.Client ), "Precondition: culled by its bounds" );

		go.Network.AlwaysTransmit = true;
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( _peers.Client ), "Precondition: always transmitting shows it" );

		SetTime( Time.Now + 10f );
		go.Network.AlwaysTransmit = false;

		AssertBoundsCullingWaits( go );
	}

	/// <summary>
	/// Hide the object by its bounds, let it back into view within the delay, then hide it until it's culled.
	/// </summary>
	private void AssertBoundsCullingWaits( GameObject go )
	{
		var client = _peers.Client;
		IDeltaSnapshot net = go._net;
		client.Messages.Clear();

		client.VisibilityOrigins = [OtherRoom];
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( client ), "Bounds culling must not apply at once" );

		SetTime( Time.Now + 1.5f );
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( client ), "Bounds culling must wait for the cull delay" );

		client.VisibilityOrigins = [ObjectRoom];
		UpdateScene();
		client.VisibilityOrigins = [OtherRoom];

		SetTime( Time.Now + 1.5f );
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( client ), "Coming back into view must restart the cull delay" );

		SetTime( Time.Now + 0.6f );
		UpdateScene();
		Assert.IsFalse( net.ShouldTransmit( client ), "Out of view for the whole cull delay, it must be culled" );

		client.VisibilityOrigins = [ObjectRoom];
		UpdateScene();
		Assert.IsTrue( net.ShouldTransmit( client ), "Back in view, it must be shown again" );

		// The map can have networked objects of its own
		var cullStates = new List<bool>();
		client.ProcessMessages( InternalMessageType.SetCullState, reader =>
		{
			var id = reader.Read<Guid>();
			var culled = reader.Read<bool>();
			if ( id == go.Id ) cullStates.Add( culled );
		} );
		CollectionAssert.AreEqual( new[] { true, false }, cullStates, "The client must only be told once it's culled, and once it's back" );
	}

	private GameObject SpawnBoundsCulledObject()
	{
		_peers.Client.VisibilityOrigins = [ObjectRoom];

		var go = new GameObject();
		go.WorldPosition = ObjectRoom;
		go.NetworkSpawn();
		go.Network.AlwaysTransmit = false;
		Settle();

		Assert.IsNull( go.NetworkVisibility, "Precondition: only its bounds decide whether it's visible" );
		Assert.IsTrue( ((IDeltaSnapshot)go._net).ShouldTransmit( _peers.Client ), "Precondition: visible to the client" );
		return go;
	}

	/// <summary>
	/// Bounds are only culled by a map's compiled visibility. This map has none of its own, so it reads ours, in which
	/// <see cref="ObjectRoom"/> and <see cref="OtherRoom"/> can't see each other.
	/// </summary>
	private void LoadMapWithTwoRooms()
	{
		const string map = "maps/prefabs/advertising_board";

		_map = new GameObject( "Map" ).Components.Create<MapInstance>();
		_map.MapName = map + ".vpk";

		using ( CallbackBatch.Batch() )
		{
			_map.OnLoadInternal();
		}

		// Only wait for the map, the scene's own loading would tell the network system it finished
		for ( var i = 0; i < 1000 && !_map.IsLoaded; i++ )
			Sandbox.Tasks.SyncContext.RunBlocking( Task.Delay( 10 ) );

		Assert.IsTrue( _map.IsLoaded, "Precondition: the map loads" );

		// The map keeps what it read, so the file is only needed for the first look
		var files = FileSystem.CreateMemoryFileSystem();
		files.WriteAllBytes( map + "/world_visibility.vvis_c", TwoRoomVisibility() );
		FileSystem.Mounted.Mount( files );

		try
		{
			var visibility = _map.GetNetworkMap().Visibility;
			Assert.IsNotNull( visibility, "Precondition: the map has visibility" );
			Assert.IsFalse( visibility.IsEmpty, "Precondition: the map's visibility has rooms" );
		}
		finally
		{
			FileSystem.Mounted.UnMount( files );
			files.Dispose();
		}
	}

	private static readonly Vector3 ObjectRoom = new( -512f, 0f, 0f );
	private static readonly Vector3 OtherRoom = new( 512f, 0f, 0f );

	/// <summary>
	/// A compiled visibility 2048 units wide around the origin, split into two rooms at x = 0 that only see themselves.
	/// </summary>
	private static byte[] TwoRoomVisibility()
	{
		byte[] payload =
		[
			// One leaf holding two regions, without a list of enclosed clusters
			.. BitConverter.GetBytes( 1ul | (2ul << 32) | (0xFFFFFFul << 40) ),

			// The regions: clusters 2 and 3 (0 and 1 are reserved), with a mask each
			.. BitConverter.GetBytes( 2ul ),
			.. BitConverter.GetBytes( 3ul | (1ul << 40) ),

			// The masks: the lower and upper half of the leaf's 4x4x4 voxels in x
			.. BitConverter.GetBytes( 0x3333333333333333ul ),
			.. BitConverter.GetBytes( 0xCCCCCCCCCCCCCCCCul ),

			// What each cluster sees
			.. BitConverter.GetBytes( 0b1111u ),
			.. BitConverter.GetBytes( 0b0000u ),
			.. BitConverter.GetBytes( 0b0100u ),
			.. BitConverter.GetBytes( 0b1000u )
		];

		// Binary KeyValues3 version 0: the strings, then each value after its type
		var names = new List<string>();

		byte[] Member( string name, byte[] value )
		{
			names.Add( name );
			return [.. BitConverter.GetBytes( names.Count - 1 ), .. value];
		}

		byte[] Int( int value ) => [11, .. BitConverter.GetBytes( value )];
		byte[] Ints( params int[] values ) => [8, .. BitConverter.GetBytes( values.Length ), .. values.SelectMany( x => Int( x ) )];
		byte[] Members( params byte[][] members ) => [9, .. BitConverter.GetBytes( members.Length ), .. members.SelectMany( x => x )];
		byte[] Block( string name, int offset, int count )
			=> Member( name, Members( Member( "m_nOffset", Int( offset ) ), Member( "m_nElementCount", Int( count ) ) ) );

		var root = Members(
			Member( "m_nBaseClusterCount", Int( 4 ) ),
			Member( "m_nPVSBytesPerCluster", Int( 4 ) ),
			Member( "m_vMinBounds", Ints( -1024, -1024, -1024 ) ),
			Member( "m_vMaxBounds", Ints( 1024, 1024, 1024 ) ),
			Member( "m_flGridSize", Int( 512 ) ),
			Block( "m_NodeBlock", 0, 1 ),
			Block( "m_RegionBlock", 8, 2 ),
			Block( "m_EnclosedClusterListBlock", 0, 0 ),
			Block( "m_EnclosedClustersBlock", 0, 0 ),
			Block( "m_MasksBlock", 24, 2 ),
			Block( "m_nVisBlocks", 40, 16 ) );

		byte[] data =
		[
			.. "VKV\x03"u8,
			.. new Guid( "1b860500-f7d8-40c1-ad82-75a48267e714" ).ToByteArray(),
			.. new byte[16],
			.. BitConverter.GetBytes( names.Count ),
			.. names.SelectMany( x => System.Text.Encoding.ASCII.GetBytes( x + "\0" ) ),
			.. root,
			.. BitConverter.GetBytes( uint.MaxValue )
		];

		// The resource: its header, a table of two blocks with offsets from where they're written, then the blocks
		const int start = 40;
		return
		[
			.. BitConverter.GetBytes( start + data.Length + payload.Length ),
			.. BitConverter.GetBytes( (ushort)12 ),
			.. BitConverter.GetBytes( (ushort)7 ),
			.. BitConverter.GetBytes( 8 ),
			.. BitConverter.GetBytes( 2 ),
			.. "DATA"u8,
			.. BitConverter.GetBytes( start - 20 ),
			.. BitConverter.GetBytes( data.Length ),
			.. "VXVS"u8,
			.. BitConverter.GetBytes( start + data.Length - 32 ),
			.. BitConverter.GetBytes( payload.Length ),
			.. data,
			.. payload
		];
	}

	/// <summary>
	/// The client's side of issue #10982: the network tick that tells it a remote player died also hides that player.
	/// </summary>
	[TestMethod]
	public void ClientHidesDeadPlayerInTheTickItsDeathArrives()
	{
		var state = new GameObject( "Player state" ).Components.Create<DeathStateComponent>();
		state.GameObject.NetworkSpawn();

		var player = new GameObject( "Player" );
		player.Components.Create<HiddenWhenDeadComponent>().State = state;
		player.NetworkSpawn( new NetworkSpawnOptions { AlwaysTransmit = false } );

		var clientScene = new Scene();
		TickClient( clientScene );

		var clientState = clientScene.Directory.FindByGuid( state.GameObject.Id )?.Components.Get<DeathStateComponent>();
		var clientPlayer = clientScene.Directory.FindByGuid( player.Id );
		Assert.IsNotNull( clientState, "Precondition: the client has the player's state" );
		Assert.IsNotNull( clientPlayer, "Precondition: the client has the player" );
		Assert.IsFalse( clientState.Dead );
		Assert.IsTrue( clientPlayer.Active, "Precondition: the client sees the living player" );

		SetTime( Time.Now + 0.1f );
		state.Dead = true;
		TickClient( clientScene );

		Assert.IsTrue( clientState.Dead, "Precondition: the client knows about the death" );
		Assert.IsFalse( clientPlayer.Active, "The client must not keep seeing a player it knows is dead" );

		SetTime( Time.Now + 0.1f );
		state.Dead = false;
		TickClient( clientScene );

		Assert.IsFalse( clientState.Dead );
		Assert.IsTrue( clientPlayer.Active, "The respawned player must be visible again" );
	}

	[TestMethod]
	public void ObjectStaysScheduledUntilLatestStateIsAcknowledged()
	{
		var go = new GameObject();
		go.NetworkSpawn();
		Settle();

		go.WorldPosition = Vector3.Up * 128f;
		UpdateScene();

		go.WorldPosition = Vector3.Up * 256f;
		Acknowledge( _peers.Client );
		UpdateScene();

		Assert.IsFalse( go._net.IsFullyUpdated, "An ACK for the old position must not acknowledge the new position" );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0 );

		_peers.Client.Messages.Clear();
		SetTime( Time.Now + 1.1f );
		UpdateScene();

		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "The lost final update must be retransmitted" );
		Assert.IsTrue( go._net.IsDirty );

		Acknowledge( _peers.Client );
		UpdateScene();

		Assert.IsTrue( go._net.IsFullyUpdated );
		Assert.IsFalse( go._net.IsDirty );
	}

	[TestMethod]
	public void VisibilityChecksWakeHiddenObjectWhileGameTimeIsPaused()
	{
		var (go, visibility) = CreateDormantHiddenObject();

		_peers.Client.Messages.Clear();
		visibility.Visible = true;
		var now = RealTime.NowDouble;

		for ( var i = 1; i <= 4; i++ )
		{
			RealTime.SimulatedNow = now + i * 0.25;
			UpdateScene();
		}

		Assert.IsFalse( go._net.IsDeltaDormant, "Visibility must wake in real time even while paused" );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0 );
	}

	[TestMethod]
	public void SyncChangesReplicateWhileGameIsPaused()
	{
		var go = new GameObject();
		var containers = go.Components.Create<DormancyTestComponent>();
		var counter = go.Components.Create<UpdateCounter>();
		containers.SyncDictionary = new NetDictionary<int, int>();
		go.NetworkSpawn();

		Settle();

		// What a client holds for this object's dictionary, fed only by what the host sends
		var slot = NetworkObject.GetPropertySlot( $"{typeof( DormancyTestComponent ).FullName}.{nameof( DormancyTestComponent.SyncDictionary )}".FastHash(), containers.Id );
		Assert.IsTrue( go._net.dataTable.IsRegistered( slot ), "Precondition: the dictionary is in the network table" );

		using var replica = new NetDictionary<int, int>();
		using var receiver = new NetworkTable();
		receiver.Register( slot, new NetworkTable.Entry
		{
			TargetType = replica.GetType(),
			GetValue = () => replica
		} );

		try
		{
			Game.IsPaused = true;

			// A change made from an RPC, UI or console while the simulation is paused
			containers.SyncDictionary[1] = 42;
			_peers.Client.Messages.Clear();

			// Keep the scene clock on the timeline the earlier updates were sent on
			_scene.UpdateTimeFromHost( Time.NowDouble );

			// Run paused frames on the normal real-time network schedule, across several send intervals
			var start = RealTime.NowDouble;
			var frame = _scene.NetworkRate / 2.0;
			for ( var i = 1; i <= 6; i++ )
			{
				RealTime.SimulatedNow = start + i * frame;
				_scene.GameTick( frame );
			}

			foreach ( var message in _peers.Client.Messages.Select( x => x.Payload ).OfType<ObjectNetworkTableMsg>().Where( x => x.Guid == go.Id ) )
			{
				var reader = ByteStream.CreateReader( message.TableData );
				receiver.Read( ref reader );
				reader.Dispose();
			}

			Assert.IsTrue( replica.TryGetValue( 1, out var value ), "[Sync] changes must replicate while the game is paused" );
			Assert.AreEqual( 42, value );
			Assert.AreEqual( 0, counter.Updates, "Scene updates must stay suspended while paused" );
			Assert.AreEqual( 0, counter.FixedUpdates, "Fixed updates must stay suspended while paused" );
		}
		finally
		{
			Game.IsPaused = false;
		}
	}

	[TestMethod]
	public void SleepingObjectBecomesVisibleOnTheNextTick()
	{
		var (go, visibility) = CreateDormantHiddenObject();

		SetTime( Time.Now + 0.01f );
		UpdateScene();

		_peers.Client.Messages.Clear();
		visibility.Visible = true;
		SetTime( Time.Now + 0.01f );
		UpdateScene();

		Assert.IsFalse( go._net.IsDeltaDormant, "Visibility must be re-checked every tick" );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0 );
	}

	[TestMethod]
	public void RefreshThatEnablesCullingKeepsVisibilityChecked()
	{
		var go = new GameObject();
		go.Components.Create<VisibilityController>();
		go.NetworkSpawn();
		Assert.IsTrue( go.Network.AlwaysTransmit );

		var json = go.Serialize();
		json[GameObject.JsonKeys.AlwaysTransmit] = false;
		go.NetworkRefresh( json, true );
		Assert.IsFalse( go.Network.AlwaysTransmit );

		for ( var i = 0; i < 60 && !go._net.IsDeltaDormant; i++ )
		{
			SetTime( StartTime + i * 0.1f );
			UpdateScene();
			Acknowledge( _peers.Client );
		}

		Assert.IsTrue( go._net.IsDeltaDormant, "A settled object must still be culled after a refresh turns culling on" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void EnablingAlwaysTransmitWakesHiddenObject( bool refresh )
	{
		var (go, _) = CreateDormantHiddenObject();
		Assert.IsFalse( go._net.IsDirty, "Precondition: the hidden object has settled" );
		var clearGeneration = go._net.LocalSnapshotState.ClearGeneration;
		_peers.Client.Messages.Clear();

		if ( refresh )
		{
			var json = go.Serialize();
			json[GameObject.JsonKeys.AlwaysTransmit] = true;
			go.NetworkRefresh( json, true );
		}
		else
		{
			go.Network.AlwaysTransmit = true;
		}

		Assert.IsTrue( go._net.IsDirty, "Changing transmit policy must schedule the hidden object" );
		Assert.IsTrue( go._net.LocalSnapshotState.ClearGeneration > clearGeneration, "Old acknowledgements must not suppress transmission to previously culled peers" );
		UpdateScene();

		Assert.IsFalse( go._net.IsDeltaDormant );
		var uncullReceived = false;
		_peers.Client.ProcessMessages( InternalMessageType.SetCullState, reader =>
		{
			Assert.AreEqual( go.Id, reader.Read<Guid>() );
			Assert.IsFalse( reader.Read<bool>() );
			uncullReceived = true;
		} );
		Assert.IsTrue( uncullReceived, "The client must be told the object is visible again" );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "The previously hidden state must be sent immediately" );
	}

	[TestMethod]
	public void RefreshWakesSettledObject()
	{
		var go = new GameObject();
		go.NetworkSpawn();

		Settle();
		Assert.IsFalse( go._net.IsDirty );

		go.Network.Refresh();

		Assert.IsTrue( go._net.IsDirty, "A refresh must schedule the object so rejected values are sent again" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ChangesWhileAloneAreNotReplayedAfterJoinBaseline( bool dictionary )
	{
		var go = new GameObject();
		go.NetworkSpawn();

		using IDisposable source = dictionary ? new NetDictionary<int, int>() : new NetList<int>();
		using IDisposable replica = dictionary ? new NetDictionary<int, int>() : new NetList<int>();

		go._net.dataTable.Register( 100, new NetworkTable.Entry
		{
			TargetType = source.GetType(),
			GetValue = () => source
		} );

		using var receiver = new NetworkTable();
		receiver.Register( 100, new NetworkTable.Entry
		{
			TargetType = replica.GetType(),
			GetValue = () => replica
		} );

		void Apply( byte[] data )
		{
			var reader = ByteStream.CreateReader( data );
			receiver.Read( ref reader );
			reader.Dispose();
		}

		Settle();
		_peers.Client.State = Connection.ChannelState.Unconnected;
		UpdateScene();

		if ( source is NetList<int> sourceList )
			sourceList.Add( 10 );
		else if ( source is NetDictionary<int, int> sourceDictionary )
			sourceDictionary[1] = 10;

		UpdateScene();

		Assert.IsTrue( source is INetworkSerializer { HasChanges: false }, "No-recipient changes must be retired before a peer joins" );

		var baseline = ByteStream.Create( 256 );
		go._net.dataTable.WriteAllReliable( ref baseline );
		Apply( baseline.ToArray() );
		baseline.Dispose();

		_peers.Client.Messages.Clear();
		_peers.Client.State = Connection.ChannelState.Connected;
		UpdateScene();

		foreach ( var message in _peers.Client.Messages.Select( x => x.Payload ).OfType<ObjectNetworkTableMsg>() )
			Apply( message.TableData );

		if ( source is not IEnumerable sourceItems || replica is not IEnumerable replicaItems )
		{
			Assert.Fail( "Source and replica must both be collections" );
			return;
		}

		CollectionAssert.AreEqual( sourceItems.Cast<object>().ToArray(), replicaItems.Cast<object>().ToArray() );
	}

	[TestMethod]
	public void NewConnectionAndReconnectionReceiveSleepingObject()
	{
		var go = new GameObject();
		go.NetworkSpawn();
		Settle();

		var latecomer = new TestConnection( Guid.NewGuid() );
		var network = SceneNetworkSystem.Instance.NetworkSystem;
		network.OnConnected( latecomer );
		latecomer.State = Connection.ChannelState.Connected;

		UpdateScene();
		Assert.IsTrue( ClusterCount( latecomer ) > 0, "A new connection must receive an already sleeping object" );
		Assert.IsFalse( go._net.IsFullyUpdated );

		Settle( latecomer );
		Assert.IsFalse( go._net.IsDirty );

		go._net.RemoveConnection( latecomer.Id );
		SceneNetworkSystem.Instance.DeltaSnapshots.RemoveConnection( latecomer );
		network.OnDisconnected( latecomer );
		UpdateScene();

		var reconnected = new TestConnection( latecomer.Id );
		network.OnConnected( reconnected );
		reconnected.State = Connection.ChannelState.Connected;
		UpdateScene();

		Assert.IsTrue( ClusterCount( reconnected ) > 0, "A reconnected peer must not inherit old acknowledgements" );
		Assert.IsFalse( go._net.IsFullyUpdated );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DestroyedPendingObjectsAreRetired( bool offline )
	{
		var survivor = new GameObject();
		survivor.NetworkSpawn();
		Settle();

		var pending = _scene._dirtyNetworkObjects;
		var system = SceneNetworkSystem.Instance;

		try
		{
			if ( offline )
				SceneNetworkSystem.Instance = null;

			for ( var i = 0; i < 4; i++ )
			{
				var go = new GameObject();
				go.Components.Create<DormancyTestComponent>();
				go.NetworkSpawn();
				go.DestroyImmediate();
			}

			survivor.WorldPosition = Vector3.Up * 128f;
			_peers.Client.Messages.Clear();
			UpdateScene();

			CollectionAssert.AreEqual( new List<NetworkObject> { survivor._net }, pending, "Cleanup must retain only live pending state" );
		}
		finally
		{
			SceneNetworkSystem.Instance = system;
		}

		UpdateScene();

		Assert.AreEqual( 1, _scene.networkedObjects.Count );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "Surviving pending state must replicate" );

		Settle();

		Assert.AreEqual( 0, pending.Count, "Acknowledged survivors and destroyed entries must leave the pending list" );
	}

	[TestMethod]
	public void VisibilityCallbackCanDestroyNetworkObjects() => ChangeNetworkObjectsInVisibilityCallback( spawn: false );

	[TestMethod]
	public void VisibilityCallbackCanSpawnNetworkObjects() => ChangeNetworkObjectsInVisibilityCallback( spawn: true );

	private void ChangeNetworkObjectsInVisibilityCallback( bool spawn )
	{
		GameObject[] objects = [new GameObject(), new GameObject()];
		var armed = false;
		var changed = false;

		foreach ( var go in objects )
		{
			var visibility = go.Components.Create<VisibilityController>();
			visibility.OnCheck = () =>
			{
				if ( !armed || changed ) return;

				changed = true;
				if ( spawn )
				{
					var spawned = new GameObject();
					spawned.NetworkSpawn();
					spawned.Network.AlwaysTransmit = false;
				}
				else
				{
					objects.First( x => x != go ).DestroyImmediate();
				}
			};

			go.NetworkSpawn();
			go.Network.AlwaysTransmit = false;
		}

		Settle();

		// Hidden objects stay pending until they've been culled long enough to go dormant
		SetTime( Time.Now + 3f );
		UpdateScene();
		Assert.IsTrue( objects.All( x => !x._net.IsDirty ), "Precondition: both objects are only visibility probed" );

		armed = true;
		UpdateScene();

		Assert.IsTrue( changed );
		Assert.AreEqual( spawn ? 3 : 1, _scene.networkedObjects.Count );
	}

	/// <summary>
	/// A visible object can destroy itself in its own callback while saying it's hidden, there's nothing left to cull.
	/// </summary>
	[TestMethod]
	public void VisibilityCallbackCanDestroyItsOwnObject()
		=> StopNetworkingInOwnVisibilityCallback<ObjectDestroyMsg>( go => go.DestroyImmediate() );

	/// <summary>
	/// Same as <see cref="VisibilityCallbackCanDestroyItsOwnObject"/>, for a callback that stops networking the object.
	/// </summary>
	[TestMethod]
	public void VisibilityCallbackCanDetachItsOwnObject()
		=> StopNetworkingInOwnVisibilityCallback<ObjectDetachMsg>( go => go.NetworkMode = NetworkMode.Snapshot );

	private void StopNetworkingInOwnVisibilityCallback<TMessage>( Action<GameObject> stop )
	{
		// With a second client, the first one's check mustn't be followed by another
		var other = new TestConnection( Guid.NewGuid() );
		SceneNetworkSystem.Instance.NetworkSystem.OnConnected( other );
		other.State = Connection.ChannelState.Connected;
		TestConnection[] clients = [_peers.Client, other];

		var settled = new GameObject();
		var pending = new GameObject();
		var containers = pending.Components.Create<DormancyTestComponent>();
		containers.SyncList = new NetList<int>();
		containers.SyncDictionary = new NetDictionary<int, int>();

		var armed = false;
		var checks = 0;
		GameObject[] objects = [settled, pending];
		foreach ( var go in objects )
		{
			var visibility = go.Components.Create<VisibilityController>();
			visibility.Visible = true;
			visibility.OnCheck = () =>
			{
				if ( !armed ) return;

				checks++;
				visibility.Visible = false;
				stop( go );
			};

			go.NetworkSpawn();
			go.Network.AlwaysTransmit = false;
		}

		Settle( other );

		// One is only visibility probed, the other is checked while sending its changes
		pending.WorldPosition = Vector3.Up * 128f;
		containers.SyncList.Add( 1 );
		Assert.IsFalse( settled._net.IsDirty, "Precondition: the settled object is only visibility probed" );
		Assert.IsTrue( pending._net.IsDirty, "Precondition: the changed object is waiting to be sent" );
		Assert.IsTrue( objects.All( x => clients.All( ((IDeltaSnapshot)x._net).ShouldTransmit ) ), "Precondition: both objects are visible to both clients" );

		foreach ( var client in clients )
			client.Messages.Clear();

		armed = true;
		NullReferenceException thrown = null;
		try
		{
			UpdateScene();
		}
		catch ( NullReferenceException e )
		{
			thrown = e;
		}

		Assert.IsNull( thrown, "An object that's gone must be skipped, not used" );
		Assert.AreEqual( 2, checks, "Each object must only be checked until it's gone" );
		Assert.IsTrue( objects.All( x => x._net is null ), "Neither object is networked anymore" );
		Assert.AreEqual( 0, _scene.networkedObjects.Count );
		Assert.AreEqual( 0, _scene._dirtyNetworkObjects.Count, "Neither object may stay scheduled" );

		foreach ( var client in clients )
		{
			Assert.AreEqual( 2, client.Messages.Count( x => x.Payload is TMessage ), "Every client must be told about both objects" );
			Assert.IsFalse( client.Messages.Any( x => x.Type == InternalMessageType.SetCullState ), "An object that's gone must not be culled" );
		}
	}

	[TestMethod]
	public void RegisteringPolledEntriesWakesSettledObject()
	{
		var go = new GameObject();
		go.NetworkSpawn();
		Settle();
		Assert.IsFalse( go._net.IsDirty, "Precondition: the object has settled" );

		go.Components.Create<PolledTestComponent>();
		go._net.RegisterPropertiesRecursive();

		Assert.IsTrue( go._net.IsDirty, "Entries that can't report changes must put the object back in the capture set" );
	}

	[TestMethod]
	public void MutationAfterCaptureCannotBeDroppedByAcknowledgements()
	{
		var subject = new GameObject();
		var later = new GameObject();
		subject.NetworkSpawn();
		later.NetworkSpawn();

		var armed = false;
		RegisterQuery( later, typeof( int ), () =>
		{
			if ( armed )
			{
				armed = false;
				subject.WorldPosition = Vector3.Up * 256f;
			}

			return 0;
		} );

		Settle();

		subject.WorldPosition = Vector3.Up * 128f;
		Connection[] targets = [_peers.Client];
		SceneNetworkSystem.Instance.DeltaSnapshots.Send( [subject._net], targets );
		Acknowledge( _peers.Client );

		armed = true;
		SceneNetworkSystem.Instance.DeltaSnapshots.Send( [subject._net, later._net], targets );

		Assert.IsFalse( subject._net.IsFullyUpdated, "An earlier capture cannot acknowledge a later mutation" );

		_peers.Client.Messages.Clear();
		UpdateScene();

		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "The later mutation must still be transmitted" );

		Settle();

		Assert.IsFalse( subject._net.IsDirty );
	}

	[TestMethod]
	public void WorkerTransformAfterNetworkUpdateIsSentInTheSameFrame()
	{
		var go = new GameObject();
		go.NetworkSpawn();
		Settle();
		Assert.IsFalse( go._net.IsDirty, "Precondition: the object has settled" );

		_scene._nextNetworkUpdate = double.NegativeInfinity;
		var system = _scene.SceneNetworkUpdate();
		_peers.Client.Messages.Clear();

		// Animation workers finish after the start-of-frame network update, before snapshots are captured.
		Task.Run( () => go.Transform.SetLocalTransformFast( new Transform( Vector3.Up * 128f ) ) ).GetAwaiter().GetResult();
		_scene.SceneNetworkSnapshots( system );

		Assert.IsTrue( go._net.IsDirty, "The worker wake must be applied before this frame's capture" );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "The moved object must replicate without waiting for another network tick" );
	}

	[TestMethod]
	public void TransformsSetOffTheMainThreadAreEachScheduledOnce()
	{
		var objects = new GameObject[1024];
		for ( var i = 0; i < objects.Length; i++ )
		{
			objects[i] = new GameObject();
			objects[i].NetworkSpawn();
		}

		Settle();
		Assert.AreEqual( 0, _scene._dirtyNetworkObjects.Count, "Precondition: every object has settled" );

		// Animation sets bone and attachment transforms from worker threads like this.
		Parallel.For( 0, objects.Length, i => objects[i].Transform.SetLocalTransformFast( new Transform( Vector3.Up * (i + 1) ) ) );

		_peers.Client.Messages.Clear();
		UpdateScene();

		CollectionAssert.AreEquivalent( objects.Select( x => x._net ).ToList(), _scene._dirtyNetworkObjects );
		Assert.IsTrue( ClusterCount( _peers.Client ) > 0, "Every moved object must replicate" );
	}

	private (GameObject Object, VisibilityController Visibility) CreateDormantHiddenObject()
	{
		var go = new GameObject();
		var visibility = go.Components.Create<VisibilityController>();
		go.NetworkSpawn();
		go.Network.AlwaysTransmit = false;

		for ( var i = 0; i < 45; i++ )
		{
			SetTime( StartTime + i * 0.1f );
			UpdateScene();
			Acknowledge( _peers.Client );
		}

		go.WorldPosition = Vector3.Up * 50f;
		for ( var i = 0; i < 15 && !go._net.IsDeltaDormant; i++ )
		{
			SetTime( Time.Now + 0.1f );
			UpdateScene();
		}

		Assert.IsTrue( go._net.IsDeltaDormant );
		return (go, visibility);
	}

	private static void RegisterQuery( GameObject go, Type type, Func<object> getter, bool needsQuery = true )
	{
		go._net.dataTable.Register( 100, new NetworkTable.Entry
		{
			TargetType = type,
			NeedsQuery = needsQuery,
			GetValue = getter
		} );
		go._net.MarkDirty();
	}

	private static void SetTime( float now )
	{
		Time.Now = now;
		Time.NowDouble = now;
		RealTime.SimulatedNow = now;
	}

	private static void SetGameTime( double now )
	{
		Time.Now = (float)now;
		Time.NowDouble = now;
	}

	private void UpdateScene()
	{
		// Bypass only the real-time rate limiter, not the scene scheduler or sender.
		_scene._nextNetworkUpdate = double.NegativeInfinity;

		if ( _scene.SceneNetworkUpdate() is { } system )
		{
			_scene.SendClientTick( system );
			_scene.SceneNetworkSnapshots( system );
		}
	}

	/// <summary>
	/// Run one host network tick and have the client handle everything it was sent, in its own scene.
	/// </summary>
	private void TickClient( Scene clientScene )
	{
		UpdateScene();

		using ( clientScene.Push() )
		{
			_peers.BecomeClient();
			_peers.ProcessMessages();
		}

		_peers.BecomeHost();
		Acknowledge( _peers.Client );
	}

	private static int ClusterCount( TestConnection connection )
		=> connection.Messages.Count( x => x.Type == InternalMessageType.DeltaSnapshotCluster );

	private void Settle( params TestConnection[] extra )
	{
		for ( var i = 0; i < 3; i++ )
		{
			UpdateScene();
			Acknowledge( _peers.Client );

			foreach ( var connection in extra )
				Acknowledge( connection );
		}

		SetTime( (float)RealTime.NowDouble + 1.1f );
		UpdateScene();
	}

	private static void Acknowledge( TestConnection connection )
	{
		connection.ProcessMessages( InternalMessageType.DeltaSnapshotCluster, reader =>
		{
			reader.Read<int>();

			// Same layout as DeltaSnapshotSystem.FlushAcks: cluster count, then each cluster id and its invalid snapshot count.
			using var ack = ByteStream.Create( 6 );
			ack.Write( (ushort)1 );
			ack.Write( reader.Read<ushort>() );
			ack.Write( (ushort)0 );

			using var incoming = ByteStream.CreateReader( ack.ToSpan() );
			SceneNetworkSystem.Instance.DeltaSnapshots.OnDeltaSnapshotClusterAck( connection, incoming );
		} );

		connection.Messages.Clear();
	}

	private class VisibilityController : Component, Component.INetworkVisible
	{
		public bool Visible;
		public Action OnCheck;

		public bool IsVisibleToConnection( Connection connection, in BBox worldBounds )
		{
			OnCheck?.Invoke();
			return Visible;
		}
	}

	private class DeathStateComponent : Component
	{
		// Polled, sync setters aren't wrapped in this assembly
#pragma warning disable CS0618
		[Sync( SyncFlags.Query )]
#pragma warning restore CS0618
		public bool Dead { get; set; }
	}

	private class HiddenWhenDeadComponent : Component, Component.INetworkVisible
	{
		public DeathStateComponent State;

		public bool IsVisibleToConnection( Connection connection, in BBox worldBounds ) => !State.Dead;
	}

	private class PolledTestComponent : Component
	{
		[Sync] public List<int> Plain { get; set; } = new();
	}

	private class HostPolledTestComponent : Component
	{
		[Sync( SyncFlags.FromHost )] public List<int> Plain { get; set; } = new();
	}

	private class UpdateCounter : Component
	{
		public int Updates;
		public int FixedUpdates;

		protected override void OnUpdate() => Updates++;
		protected override void OnFixedUpdate() => FixedUpdates++;
	}

	private class DormancyTestComponent : Component
	{
		[Sync] public NetList<int> SyncList { get; set; }
		[Sync] public NetDictionary<int, int> SyncDictionary { get; set; }
	}
}
