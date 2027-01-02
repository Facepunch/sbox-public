using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Utility;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;

namespace Sandbox;

/// <summary>
/// This is created and referenced by the network system, as a way to route.
/// </summary>
[Expose]
public partial class SceneNetworkSystem : GameNetworkSystem
{
	internal static SceneNetworkSystem Instance { get; set; }
	internal DeltaSnapshotSystem DeltaSnapshots { get; private set; }

	private List<NetworkObject> BatchSpawnList { get; set; } = [];
	private static bool IsSuppressingDestroyMessages { get; set; }
	private static bool IsSuppressingSpawnMessages { get; set; }
	private bool IsBatchNetworkSpawning { get; set; }
	private int BatchNetworkSpawnCount { get; set; }

	internal override bool CanSnapshot => Game.ActiveScene.IsValid() && !Game.ActiveScene.IsLoading;

	internal override bool ChangesObjects( object msg ) => msg is ObjectCreateBatchMsg or ObjectCreateMsg or ObjectRefreshMsg
		or ObjectRefreshComponentMsg or ObjectRefreshDescendantMsg or ObjectDestroyMsg or ObjectDestroyComponentMsg
		or ObjectDestroyDescendantMsg or ObjectDetachMsg or ObjectNetworkTableMsg or SceneNetworkTableMsg;

	internal SceneNetworkSystem( Internal.TypeLibrary typeLibrary, NetworkSystem system )
	{
		Instance = this;
		Input.ResetNetworkInput();
		DeltaSnapshots = new( this );

		Library = typeLibrary;
		NetworkSystem = system;

		AddHandler<ObjectCreateBatchMsg>( OnObjectCreateBatch );
		AddHandler<ObjectCreateMsg>( OnObjectCreate );
		AddHandler<ObjectRefreshMsg>( OnObjectRefresh );
		AddHandler<ObjectDestroyComponentMsg>( OnObjectDestroyComponent );
		AddHandler<ObjectDestroyDescendantMsg>( OnObjectDestroyDescendant );
		AddHandler<ObjectRefreshComponentMsg>( OnObjectRefreshComponent );
		AddHandler<ObjectRefreshDescendantMsg>( OnObjectRefreshDescendant );
		AddHandler<ObjectRefreshMsgAck>( OnObjectRefreshAck );
		AddHandler<ObjectDestroyMsg>( OnObjectDestroy );
		AddHandler<ObjectDetachMsg>( OnObjectDetach );
		AddHandler<ObjectNetworkTableMsg>( OnNetworkTableChanges );
		AddHandler<SceneNetworkTableMsg>( OnNetworkTableChanges );
		AddHandler<LoadSceneBeginMsg>( OnLoadSceneMsg );
		AddHandler<LoadSceneSnapshotMsg>( OnLoadSceneSnapshotMsg );
		AddHandler<LoadSceneRequestSnapshotMsg>( OnLoadSceneRequestSnapshotMsg );
		AddHandler<SceneLoadedMsg>( OnSceneLoadedMsg );
	}

	internal void OnHotload()
	{
		DeltaSnapshots.Reset();
	}

	internal override void OnRpcMessage( ByteStream data, Connection source )
	{
		Rpc.IncomingRpc( data, source );
	}

	internal override void AfterIncomingMessages()
	{
		DeltaSnapshots.FlushAcks();
	}

	/// <summary>
	/// Any <see cref="GameObject">GameObjects</see> created within this scope will not send spawn messages to other clients.
	/// </summary>
	internal static IDisposable SuppressSpawnMessages()
	{
		IsSuppressingSpawnMessages = true;

		return new DisposeAction( () =>
		{
			IsSuppressingSpawnMessages = false;
		} );
	}

	/// <summary>
	/// Any <see cref="GameObject">GameObjects</see> destroyed within this scope will not send destroy messages to other clients.
	/// </summary>
	internal static IDisposable SuppressDestroyMessages()
	{
		IsSuppressingDestroyMessages = true;

		return new DisposeAction( () =>
		{
			IsSuppressingDestroyMessages = false;
		} );
	}

	/// <summary>
	/// Which scene load each peer was sent, until they've loaded it.
	/// </summary>
	internal readonly Dictionary<Guid, Guid> PendingSceneLoads = new();
	private ClientSceneLoad PendingClientSceneLoad;

	private sealed class ClientSceneLoad( LoadSceneBeginMsg message, Connection host, Connection local )
	{
		public readonly Guid Id = message.Id;
		public readonly Guid SceneId = message.SceneId;
		public readonly Connection Host = host;
		public readonly Connection Local = local;
		public readonly Guid? HandshakeId = local.HandshakeId;
		public bool HasSnapshot;
		public bool OwnBar;
	}

	private bool IsCurrentSceneLoad( ClientSceneLoad load ) => load is not null
		&& ReferenceEquals( PendingClientSceneLoad, load ) && NetworkSystem.GameSystem == this
		&& NetworkSystem.IsCurrentClientHandshake( load.Host, load.Local, load.HandshakeId );

	/// <summary>
	/// Load a scene for all other clients. This can only be called by the host, once it knows what it's loading and
	/// before it builds it: every client drops its scene, gets the map, and asks for ours - which they get once it's
	/// finished loading.
	/// </summary>
	internal void LoadSceneBroadcast( SceneLoadOptions options )
	{
		if ( !Networking.IsActive || !Networking.IsHost )
			return;

		var loadingLastScene = PendingSceneLoads.Count > 0 ? PendingSceneLoads.Keys.ToHashSet() : null;

		// Clear all pending scene loads before we load a new scene
		PendingSceneLoads.Clear();

		var loadMsg = new LoadSceneBeginMsg
		{
			Target = options.Target,
			SceneId = Game.ActiveScene.Id,
			Id = Guid.NewGuid()
		};

		var msg = ByteStream.Create( 256 );
		msg.Write( InternalMessageType.Packed );

		Networking.System.Serialize( loadMsg, ref msg );

		foreach ( var c in Connection.All )
		{
			if ( c == Connection.Local )
				continue;

			// Someone still loading the last scene comes along to this one, however far they got
			var loadingLast = c.State >= Connection.ChannelState.MountVPKs && loadingLastScene?.Contains( c.Id ) == true;

			if ( c.State < Connection.ChannelState.Snapshot && !loadingLast )
				continue;

			// Their join snapshot is of the old scene, and they're only in once its handshake finishes
			if ( c.State < Connection.ChannelState.Connected && !loadingLast && !NetworkSystem.IsResyncing( c ) )
			{
				NetworkSystem.StartHandshake( c );
				continue;
			}

			PendingSceneLoads[c.Id] = loadMsg.Id;
			c.SendStream( msg );
			c.State = Connection.ChannelState.MountVPKs;
		}

		msg.Dispose();
	}

	/// <summary>
	/// Start a network spawn batch. Any networked objects created within this scope
	/// will be sent with one spawn message. This makes sure that any references are
	/// kept to child networked objects when the objects are spawned on the other side.
	/// </summary>
	/// <returns></returns>
	internal IDisposable NetworkSpawnBatch()
	{
		IsBatchNetworkSpawning = true;
		BatchNetworkSpawnCount++;

		return new DisposeAction( () =>
		{
			BatchNetworkSpawnCount--;

			if ( BatchNetworkSpawnCount > 0 )
				return;

			IsBatchNetworkSpawning = false;
			SendNetworkSpawnBatch();
		} );
	}

	private void SendNetworkSpawnBatch()
	{
		if ( BatchSpawnList.Count == 0 ) return;

		// Detach the pending list before serialization runs callbacks that can spawn objects.
		var batch = BatchSpawnList;
		BatchSpawnList = ObjectPool<List<NetworkObject>>.Get();
		try
		{
			batch.RemoveAll( static networkObject => !networkObject.PreparePendingCreate() );

			// Late joiners receive only the current snapshot.
			if ( batch.Count == 0 || !HasBroadcastRecipients() ) return;

			if ( batch.Count == 1 )
			{
				var networkObject = batch[0];
				var create = networkObject.GetCreateMessage();
				if ( !networkObject.PreparePendingCreate() ) return;
				Broadcast( create );
				foreach ( var recipient in GetFilteredConnections() )
					networkObject.MarkCreateMessageSent( recipient );
				return;
			}

			var creates = new ObjectCreateMsg[batch.Count];
			var createCount = 0;
			for ( var i = 0; i < batch.Count; i++ )
			{
				var networkObject = batch[i];
				if ( !networkObject.PreparePendingCreate() ) continue;
				creates[createCount] = networkObject.GetCreateMessage();
				batch[createCount++] = networkObject;
			}

			// A later callback can also invalidate an object already serialized above.
			var sendCount = 0;
			for ( var i = 0; i < createCount; i++ )
			{
				var networkObject = batch[i];
				if ( !networkObject.PreparePendingCreate() ) continue;
				creates[sendCount] = creates[i];
				batch[sendCount++] = networkObject;
			}

			if ( sendCount == 0 ) return;
			if ( sendCount == 1 )
			{
				Broadcast( creates[0] );
			}
			else
			{
				Array.Resize( ref creates, sendCount );
				Broadcast( new ObjectCreateBatchMsg { CreateMsgs = creates } );
			}

			var recipients = GetFilteredConnections().ToList();
			for ( var i = 0; i < sendCount; i++ )
			{
				foreach ( var recipient in recipients )
					batch[i].MarkCreateMessageSent( recipient );
			}
		}
		finally
		{
			batch.Clear();
			ObjectPool<List<NetworkObject>>.Return( batch );
		}
	}

	/// <summary>
	/// Broadcast the spawning of a networked object. This will add the networked object
	/// to the batch list if we're spawning as part of a batch and will ignore the spawn message
	/// entirely if we're supposed to be suppressing spawn messages.
	/// </summary>
	/// <param name="networkObject"></param>
	internal void NetworkSpawnBroadcast( NetworkObject networkObject )
	{
		// We're not supposed to send spawn messages right now.
		if ( IsSuppressingSpawnMessages )
			return;

		if ( IsBatchNetworkSpawning )
		{
			BatchSpawnList.Add( networkObject );
			return;
		}

		if ( !HasBroadcastRecipients() || !networkObject.CanSerializeCreate() ) return;
		var create = networkObject.GetCreateMessage();
		if ( !networkObject.CanSerializeCreate() ) return;
		Broadcast( create );

		foreach ( var recipient in GetFilteredConnections() )
		{
			networkObject.MarkCreateMessageSent( recipient );
		}
	}

	/// <summary>
	/// Broadcast the detachment of a networked object.
	/// </summary>
	/// <param name="networkObject"></param>
	internal void NetworkDetachBroadcast( NetworkObject networkObject )
	{
		var msg = new ObjectDetachMsg
		{
			Mode = networkObject.GameObject.NetworkMode,
			Guid = networkObject.GameObject.Id
		};

		Broadcast( msg );
	}

	/// <summary>
	/// Broadcast the destruction of a networked object. The message will be ignored if we're
	/// supposed to be suppressing destroy messages.
	/// </summary>
	/// <param name="networkObject"></param>
	internal void NetworkDestroyBroadcast( NetworkObject networkObject )
	{
		if ( IsSuppressingDestroyMessages )
			return;

		var msg = new ObjectDestroyMsg { Guid = networkObject.GameObject.Id };
		Broadcast( msg );
	}

	/// <summary>
	/// Called when the host has provided us with a snapshot for a newly loaded scene.
	/// </summary>
	internal async Task OnLoadSceneSnapshotMsg( LoadSceneSnapshotMsg msg, Connection connection, Guid msgId )
	{
		// Not by scene id: the host's scene takes its file's id as it builds, after it told us about the change
		var load = PendingClientSceneLoad;
		if ( !connection.IsHost || !IsCurrentSceneLoad( load ) || load.Host != connection
			|| load.Id != msg.Id || load.HasSnapshot )
			return;

		// Claim this snapshot before deserialization can re-enter the message handlers.
		load.HasSnapshot = true;
		bool IsCurrent() => IsCurrentSceneLoad( load );

		if ( load.OwnBar ) LoadProgress.Stage( "scene" );
		try
		{
			using var hold = NetworkSystem?.HoldMessages();

			if ( LoadingScreen.IsVisible )
			{
				LoadingScreen.Title = "Loading Snapshot";
				await FrameStartWaiters.Next();
			}

			if ( !IsCurrent() ) return;

			NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Snapshot, msg );
			Diagnostics.DevTools.NetworkLog.Message( Diagnostics.DevTools.NetworkLog.Kind.Snapshot, "SceneSnapshot", msg, false, connection );

			// A table update starts the download, but the snapshot can arrive before the map's files are mounted.
			// Only wait for the host's map requirement. Local projects can also have a Workshop ID.
			var target = msg.Map is null ? null : new MapReference( msg.Map );
			if ( target is { WorkshopId: > 0 } && WorkshopItems.Current is { } items
				&& items.StringTable.Entries.TryGetValue( target.Text, out var entry ) )
			{
				var info = entry.Read<WorkshopItems.ItemInfo>();
				var installed = info.TypeName == "map" && info.ResourcesReady && await items.InstallAsync( entry, loadResources: true );
				if ( !IsCurrent() ) return;
				if ( !installed )
					throw new DisconnectException( $"Couldn't load Workshop map {target.WorkshopId}" );
			}

			// The maps sent with LoadSceneBeginMsg can be out of date, because the host's maps were still
			// loading. Mount the final list before the snapshot creates objects that use files in them.
			// Mount before releasing the old list, so a VPK in both stays mounted.
			SetMountedVPKs( await MountMaps( msg.MountedVPKs ) );

			// Sync current map info with the host
			if ( !IsCurrent() ) return;
			Application.Map = target;
			if ( Application.Map is { } map )
				await map.ResolveInfoAsync();

			if ( !IsCurrent() ) return;

			await ApplySnapshotAsync( msg.Snapshot, IsCurrent );
		}
		catch ( OperationCanceledException ) when ( !IsCurrent() )
		{
			// Leaving the session cancelled the scene load. There's nothing to acknowledge.
			return;
		}

		if ( !IsCurrent() ) return;

		// Let them know we have now loaded this scene.
		var loadedMsg = new SceneLoadedMsg { SceneId = msg.SceneId, Id = msg.Id };
		connection.SendMessage( loadedMsg, NetFlags.Reliable );

		if ( IsCurrent() && Application.IsEditor )
		{
			IToolsDll.Current?.SetPlaying();
		}

		if ( IsCurrent() )
			LoadingScreen.IsVisible = false;
	}

	/// <summary>
	/// Called when a client has requested the snapshot for a newly loaded scene. This is usually
	/// once they've done any preloading that they need to do.
	/// </summary>
	private async Task OnLoadSceneRequestSnapshotMsg( LoadSceneRequestSnapshotMsg msg, Connection connection, Guid msgId )
	{
		bool IsCurrentRequest() => Networking.System == NetworkSystem && NetworkSystem.GameSystem == this
			&& NetworkSystem.IsHost && !NetworkSystem.IsDisconnecting && !NetworkSystem.IsDisconnected
			&& NetworkSystem.Connections.Contains( connection ) && connection.State == Connection.ChannelState.MountVPKs
			&& PendingSceneLoads.TryGetValue( connection.Id, out var pending ) && pending == msg.Id;

		// If this connection doesn't have a pending scene load with this id then bail.
		if ( !IsCurrentRequest() )
			return;

		// Don't send anything while the scene is still changing or loading
		try
		{
			while ( IsCurrentRequest() && (Game.ActiveScene?.IsLoading ?? false) )
				await GameTask.Yield();
		}
		catch ( OperationCanceledException ) when ( !IsCurrentRequest() )
		{
			return;
		}

		// A newer scene change has its own load id, and they'll ask again for that one - and a departed peer gets nothing
		if ( !IsCurrentRequest() || !Game.ActiveScene.IsValid() )
		{
			return;
		}

		connection.State = Connection.ChannelState.Snapshot;

		// Publish the final Workshop requirements before the snapshot that consumes them.
		NetworkSystem.SendTableUpdates();

		var maps = GetMapNames();
		var sceneId = Game.ActiveScene.Id;
		var map = Application.Map?.Text;
		SendSnapshot( connection, snapshot => new LoadSceneSnapshotMsg { SceneId = sceneId, Id = msg.Id, Snapshot = snapshot, MountedVPKs = maps, Map = map } );
	}

	/// <summary>
	/// Called when the host has told us to load a new scene.
	/// </summary>
	private async Task OnLoadSceneMsg( LoadSceneBeginMsg msg, Connection connection, Guid msgId )
	{
		var local = Connection.Local;
		if ( !connection.IsHost || local is null || NetworkSystem.GameSystem != this
			|| !NetworkSystem.IsCurrentClientHandshake( connection, local, local.HandshakeId ) )
			return;

		if ( IsCurrentSceneLoad( PendingClientSceneLoad ) && PendingClientSceneLoad.Id == msg.Id
			&& PendingClientSceneLoad.SceneId == msg.SceneId )
			return;

		var load = PendingClientSceneLoad = new ClientSceneLoad( msg, connection, local );

		// Always show the loading screen on clients when the host changes scene,
		// so they see feedback immediately instead of a frozen frame.
		var titled = Task.CompletedTask;
		if ( !Game.IsEditor )
		{
			LoadingScreen.IsVisible = true;

			LoadingScreen.ShowGame();
			load.OwnBar = LoadProgress.BeginSceneChange();

			titled = MapReference.ShowLoadingTitleAsync( msg.Target, () => IsCurrentSceneLoad( load ) );
			await LoadingScreen.WaitForIntro();
		}

		// A newer scene change came in while we waited - it's that one's to do, and it may have its scene already
		if ( !IsCurrentSceneLoad( load ) )
			return;

		// Go ahead and destroy the scene
		if ( Game.ActiveScene is not null )
		{
			var previousScene = Game.ActiveScene;
			previousScene.Destroy();
			if ( Game.ActiveScene == previousScene )
				Game.ActiveScene = null;
		}

		if ( !IsCurrentSceneLoad( load ) ) return;

		if ( load.OwnBar ) LoadProgress.Stage( "mount" );
		SetMountedVPKs( await MountMaps( msg.Target is { } target ? [target] : [] ) );

		if ( !IsCurrentSceneLoad( load ) ) return;

		// A Workshop map's already coming down, since the host required it - ours to finish, along with the map's title,
		// before we're waiting on them
		try
		{
			if ( WorkshopItems.Current is { } items ) await items.WaitForDownloadsAsync();
		}
		catch ( OperationCanceledException )
		{
			return;
		}

		await titled;
		if ( !IsCurrentSceneLoad( load ) ) return;

		// We're ready - the host sends its snapshot once it's loaded the scene itself
		if ( load.OwnBar ) LoadProgress.Stage( "server" );
		LoadingScreen.Title = "Waiting for server";

		// Let them know we would like a snapshot now.
		var loadedMsg = new LoadSceneRequestSnapshotMsg { SceneId = msg.SceneId, Id = msg.Id };
		connection.SendMessage( loadedMsg, NetFlags.Reliable );
	}

	/// <summary>
	/// Called by clients to confirm they have finished loading the new scene.
	/// </summary>
	private void OnSceneLoadedMsg( SceneLoadedMsg msg, Connection connection, Guid msgId )
	{
		// If this connection doesn't have a pending scene load with this id then bail.
		if ( !PendingSceneLoads.TryGetValue( connection.Id, out var id ) || id != msg.Id )
			return;

		var activeScene = Game.ActiveScene;

		if ( !activeScene.IsValid() || activeScene.Id != msg.SceneId )
		{
			PendingSceneLoads.Remove( connection.Id );
			return;
		}

		connection.State = Connection.ChannelState.Connected;

		PendingSceneLoads.Remove( connection.Id );
		Instance?.OnJoined( connection );
		Networking.System?.OnSceneLoaded( connection );
	}

	/// <summary>
	/// A client has joined and wants to know what VPKs to preload.
	/// </summary>
	public override void GetMountedVPKs( Connection source, ref MountedVPKsResponse msg )
	{
		msg.MountedVPKs = GetMapNames();
	}

	private static List<string> GetMapNames()
	{
		List<string> maps = new List<string>();

		// Mount scene?
		if ( Mounting.MountUtility.IsMountPath( Game.ActiveScene.Source?.ResourcePath ) )
			maps.Add( Game.ActiveScene.Source.ResourcePath );

		foreach ( var inst in Game.ActiveScene.Query<MapInstance>() )
		{
			if ( !inst.IsLoaded ) continue;

			if ( !string.IsNullOrEmpty( inst.LoadedVpkPath ) )
				maps.Add( inst.LoadedVpkPath );
			else if ( Mounting.MountUtility.IsMountPath( inst.MapName ) )
				maps.Add( inst.MapName );
		}

		return maps.Distinct().ToList();
	}

	/// <summary>
	/// Mount the VPKs from the provided server response.
	/// </summary>
	public override async Task MountVPKs( Connection source, MountedVPKsResponse msg )
	{
		// Mount any vpks early because snapshotted or networked objects can use resources within
		// This removes it's refcount at the end because the MapInstance should take over
		SetMountedVPKs( await MountMaps( msg.MountedVPKs ) );
	}

	private static readonly GameObject.SerializeOptions _snapshotSerializeOptions = new() { SceneForNetwork = true, SkipNulls = true };
	private static readonly GameObject.SerializeOptions _handoffSerializeOptions = new() { SceneForNetwork = true, SkipNulls = true, IncludeLocalObjects = true };

	static bool _snapshotWarmed;

	/// <summary>
	/// The first snapshot a host takes JITs the scene serialization path and fills its reflection caches: ~230 ms with
	/// a few thousand objects, on the frame the first player joins. Take one that's thrown away while the first scene loads instead.
	/// </summary>
	internal void WarmSnapshot()
	{
		if ( _snapshotWarmed ) return;

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		_snapshotWarmed = true;

		try
		{
			using var blobs = BlobDataSerializer.Capture( referenceMounted: true );
			NetworkJson.Serialize( scene, _snapshotSerializeOptions );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't serialize the scene for network snapshots: {e.Message}" );
		}
	}

	/// <summary>
	/// A client has joined and wants a snapshot of the world.
	/// </summary>
	public override void GetSnapshot( Connection source, ref SnapshotMsg msg )
	{
		GetSnapshot( source, ref msg, includeLocalObjects: false );
	}

	// Match a worker snapshot without changing a peer's visibility or flushing collections.
	internal SnapshotCapture CaptureForDump()
	{
		var capture = new SnapshotCapture();
		GetSnapshot( null, ref capture.Snapshot, false, capture: capture );
		return capture;
	}

	internal override SnapshotCapture CaptureSnapshot( Connection source, bool handoff = false, SnapshotCapture shared = null )
	{
		if ( shared is null && Game.ActiveScene.IsValid() )
			Game.ActiveScene.SendPendingCollectionChanges();

		var capture = new SnapshotCapture( shared );
		GetSnapshot( handoff ? null : source, ref capture.Snapshot, handoff, shared?.Snapshot, capture );
		return capture;
	}

	/// <summary>
	/// Handoff snapshot: nothing culled, NetworkMode.Never objects included.
	/// </summary>
	internal override void GetHandoffSnapshot( ref SnapshotMsg msg )
	{
		GetSnapshot( null, ref msg, includeLocalObjects: true );
	}

	private void GetSnapshot( Connection source, ref SnapshotMsg msg, bool includeLocalObjects, SnapshotMsg? shared = null, SnapshotCapture capture = null )
	{
		ThreadSafe.AssertIsMainThread();
		using var _ = PerformanceStats.Timings.Network.Scope();

		msg.Time = shared?.Time ?? Time.NowDouble;

		var analytic = new Api.Events.EventRecord( "SceneNetworkSystem.GetSnapshot" );

		if ( shared is { } common )
		{
			msg.SceneData = common.SceneData;
			msg.BlobData = common.BlobData;
			msg.BlobSources = common.BlobSources;
			msg.GameObjectSystems = common.GameObjectSystems;
		}
		else
		{
			using ( analytic.ScopeTimer( "SceneTime" ) )
			{
				// Blobs the receiver already has in a mounted file (eg. the map's scene) are referenced, not sent.
				using var blobs = BlobDataSerializer.Capture( referenceMounted: true );

				var json = NetworkJson.Serialize( Game.ActiveScene, includeLocalObjects ? _handoffSerializeOptions : _snapshotSerializeOptions, capture );
				msg.BlobSources = blobs.Sources;
				if ( capture is null )
				{
					msg.SceneData = System.Text.Encoding.UTF8.GetString( json );
					msg.BlobData = blobs.ToByteArray();
				}
				else
				{
					capture.CaptureScene( json, blobs );
				}
			}

			foreach ( var system in Game.ActiveScene.GetSystems() )
			{
				msg.GameObjectSystems.Add( new SnapshotMsg.GameObjectSystemData
				{
					SnapshotData = WriteGameObjectSystemSnapshot( system ),
					TableData = system.WriteDataTable( true ),
					Type = GlobalContext.Current.TypeLibrary.GetType( system.GetType() ).Identity,
					Id = system.Id
				} );
			}
		}

		using ( analytic.ScopeTimer( "NetworkObjectTime" ) )
		{
			using var blobs = capture is null ? null : BlobDataSerializer.Capture( referenceMounted: true );
			Game.ActiveScene.SerializeNetworkObjects( source, msg.NetworkObjects, includeLocalObjects, capture );
			capture?.CaptureObjectBlobs( blobs );
		}

		if ( capture is null )
		{
			analytic.SetValue( "SceneDataLength", msg.SceneData?.Length ?? 0 );
		}
		analytic.SetValue( "NetworkObjectCount", msg.NetworkObjects?.Count ?? 0 );
		analytic.SetValue( "GameObjectCount", Game.ActiveScene.Directory.GameObjectCount );
		analytic.SetValue( "ComponentCount", Game.ActiveScene.Directory.ComponentCount );
		analytic.SetValue( "Machine", Environment.MachineName );

		analytic.Submit();
	}

	/// <summary>
	/// Write any snapshot data from <see cref="Component.INetworkSnapshot"/> for a <see cref="GameObjectSystem"/>.
	/// </summary>
	private static byte[] WriteGameObjectSystemSnapshot( GameObjectSystem system )
	{
		if ( system is not Component.INetworkSnapshot snapshot )
			return null;

		var bs = ByteStream.Create( 512 );

		try
		{
			snapshot.WriteSnapshot( ref bs );
		}
		catch ( Exception e )
		{
			Log.Warning( e );
		}

		var snapshotData = bs.ToArray();
		bs.Dispose();

		return snapshotData;
	}

	public override void Dispose()
	{
		base.Dispose();
		PendingClientSceneLoad = null;

		MountedVPKs?.Dispose();
		MountedVPKs = null;

		if ( Instance == this )
			Instance = null;
	}

	protected string WorkoutMapName()
	{
		if ( Game.ActiveScene is null ) return "<empty>";

		foreach ( var map in Game.ActiveScene.Query<MapInstance>() )
		{
			if ( !map.Active ) continue;
			if ( !map.IsLoaded ) continue;

			return map.MapName;
		}

		return Game.ActiveScene.Name;
	}

	protected override void Tick()
	{
		if ( !Networking.IsHost )
			return;

		Networking.MapName = WorkoutMapName();
	}

	private IDisposable MountedVPKs { get; set; }

	/// <summary>
	/// Keep these mounts, releasing the ones we had. Pass them in once they're mounted, so a VPK in both stays
	/// mounted - and handlers that overlap each release what the last one kept.
	/// </summary>
	private void SetMountedVPKs( IDisposable mounted )
	{
		var previous = MountedVPKs;
		MountedVPKs = mounted;
		previous?.Dispose();
	}

	/// <summary>
	/// Mount the host's maps. Throws <see cref="DisconnectException"/> for a map we can't get - we can't play without it.
	/// </summary>
	private static async Task<IDisposable> MountMaps( List<string> maps )
	{
		// A mount scene's mount has to be mounted before the snapshot uses anything in it
		foreach ( var map in maps ?? [] )
		{
			if ( !Mounting.MountUtility.TryParse( map, out var mountIdent ) )
				continue;

			var mount = await Mounting.Directory.GetAsync( mountIdent );
			if ( mount is null || !mount.IsInstalled )
				throw new DisconnectException( $"Mount is not available: {mountIdent}" );

			LoadingScreen.Title = $"Mounting {mount.Title}";
			await Mounting.Directory.Mount( mountIdent );

			// load the scene now so that it's ready by the time we get to snapshot, which may reference
			// procedural resources and could be out of order from the MapInstance doing its thing
			if ( await SceneFile.LoadAsync( map ) is null )
				throw new DisconnectException( $"Map not found: {map}" );
		}

		var vpks = (maps ?? [])
			.Where( path => MapReference.IsAssetPath( path ) && !path.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) )
			.Select( path => Path.ChangeExtension( path, ".vpk" ) )
			.ToArray();

		foreach ( var vpk in vpks )
			NativeEngine.EngineGlue.MountWorldVPK( Path.GetFileNameWithoutExtension( vpk ), vpk );

		return new DisposeAction( () =>
		{
			foreach ( var vpk in vpks )
				NativeEngine.EngineGlue.UnmountWorldVPK( Path.GetFileNameWithoutExtension( vpk ) );
		} );
	}

	private static readonly GameObject.DeserializeOptions networkDeserializeOptionsCreate = new() { ClearAbsentFields = true };

	/// <summary>
	/// We have received a snapshot of the world.
	/// </summary>
	public override Task SetSnapshotAsync( SnapshotMsg msg ) => ApplySnapshotAsync( msg, static () => true, allowWorker: false );

	internal override Task LoadInitialSnapshotAsync( SnapshotMsg msg, Func<bool> isCurrent ) => ApplySnapshotAsync( msg, isCurrent );

	// Only detached message data is read here. Resolve resources, objects and references
	// later on the main thread, in the same callback batch as a small synchronous load.
	static (JsonObject Scene, JsonObject[] Objects) ParseSnapshot( SnapshotMsg msg )
	{
		var scene = string.IsNullOrWhiteSpace( msg.SceneData ) ? null : JsonNode.Parse( msg.SceneData ).AsObject();
		var objects = new JsonObject[msg.NetworkObjects.Count];
		for ( int i = 0; i < objects.Length; i++ )
		{
			if ( msg.NetworkObjects[i] is ObjectCreateMsg oc )
				objects[i] = JsonNode.Parse( oc.JsonData ).AsObject();
		}
		return (scene, objects);
	}

	private async Task ApplySnapshotAsync( SnapshotMsg msg, Func<bool> isCurrent, bool allowWorker = true )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !isCurrent() )
			return;

		var snapshotVPKs = MountedVPKs;

		(JsonObject Scene, JsonObject[] Objects) parsed;
		// Only yield before replacing the scene when the caller can revalidate its load.
		if ( allowWorker && (msg.SceneData?.Length >= 65536 || msg.NetworkObjects.Count >= 32 ||
			msg.NetworkObjects.Any( x => x is ObjectCreateMsg { JsonData.Length: >= 65536 } )) )
		{
			parsed = await NetworkSystem.SnapshotReaders.StartNew( () => ParseSnapshot( msg ) );
			if ( !isCurrent() ) return;
		}
		else
		{
			parsed = ParseSnapshot( msg );
		}

		// Nothing we destroy here is news to anyone
		using ( SuppressDestroyMessages() )
		{
			var previousScene = Game.ActiveScene;
			previousScene?.Destroy();

			if ( Game.ActiveScene == previousScene )
				Game.ActiveScene = null;
		}

		if ( !isCurrent() )
			return;

		var scene = Game.ActiveScene = new();
		using var snapshotScope = scene.LoadingSnapshotScope();
		// Start waiting before deserialization registers the scene's loading tasks.
		var sceneReady = scene.StartLoading( isCurrent );

		Time.Now = (float)msg.Time;
		Time.NowDouble = msg.Time;
		scene.UpdateTimeFromHost( msg.Time );

		var createdNetworkObjects = new List<(GameObject, ObjectCreateMsg)>();

		{
			using var blobs = BlobDataSerializer.LoadFromMemory( msg.BlobData, msg.BlobSources );
			using var batchGroup = CallbackBatch.Batch();

			if ( parsed.Scene is not null )
				scene.Deserialize( parsed.Scene, networkDeserializeOptionsCreate );

			for ( int i = 0; i < msg.NetworkObjects.Count; i++ )
			{
				if ( msg.NetworkObjects[i] is not ObjectCreateMsg oc )
					continue;

				// Fold blobs into the shared scope - Deserialize is deferred to the batch flush,
				// so a per-object scope would be gone before its blob data (eg. mesh) is read.
				blobs.Load( oc.BlobData );

				var go = new GameObject();
				go.Deserialize( parsed.Objects[i], networkDeserializeOptionsCreate );
				createdNetworkObjects.Add( (go, oc) );
			}

			foreach ( var (go, oc) in createdNetworkObjects )
			{
				go.NetworkSpawnRemote( oc );
			}
		}

		if ( isCurrent() )
			ReadGameObjectSystems( scene, msg );

		// Deserialization can re-enter networking and supply a new set of preloaded maps.
		if ( ReferenceEquals( MountedVPKs, snapshotVPKs ) )
		{
			MountedVPKs = null;
			snapshotVPKs?.Dispose();
		}

		await sceneReady;

		if ( !isCurrent() )
			return;

		// We can't play without what it couldn't load
		if ( scene.LoadingFailure is { } failure )
			throw new DisconnectException( failure );

		ReapplyCreateTables( createdNetworkObjects );

		if ( !isCurrent() )
			return;

		if ( scene.IsValid() )
		{
			scene.Signal( GameObjectSystem.Stage.SceneLoaded );

			if ( !isCurrent() )
				return;

			scene.RunEvent<ISceneStartup>( x => x.OnClientInitialize() );
		}

		if ( isCurrent() )
			Game.IsPlaying = true;
	}

	private static void ReadGameObjectSystems( Scene scene, SnapshotMsg msg )
	{
		foreach ( var s in msg.GameObjectSystems )
		{
			var type = GlobalContext.Current.TypeLibrary.GetTypeByIdent( s.Type );
			if ( type is null )
				continue;

			var system = scene.GetSystemByType( type );
			if ( system is null )
				continue;

			system.Id = s.Id;
			system.ReadDataTable( s.TableData );

			ReadGameObjectSystemSnapshot( system, s );
		}
	}

	/// <summary>
	/// Read any snapshot data from <see cref="Component.INetworkSnapshot"/> for a <see cref="GameObjectSystem"/>.
	/// </summary>
	private static void ReadGameObjectSystemSnapshot( GameObjectSystem system, SnapshotMsg.GameObjectSystemData s )
	{
		if ( system is not Component.INetworkSnapshot snapshot )
			return;

		if ( s.SnapshotData is null )
			return;

		var bs = ByteStream.CreateReader( s.SnapshotData );

		try
		{
			snapshot.ReadSnapshot( ref bs );
		}
		catch ( Exception e )
		{
			Log.Warning( e );
		}

		bs.Dispose();
	}

	internal override async Task OnConnecting( Connection channel, CancellationToken left )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		foreach ( var listener in scene.GetAll<Component.INetworkListener>().ToArray() )
		{
			if ( left.IsCancellationRequested ) return;
			if ( listener is IValid { IsValid: false } ) continue;

			try
			{
				await listener.OnConnecting( channel, left );
			}
			catch ( OperationCanceledException ) when ( left.IsCancellationRequested )
			{
				return;
			}
			catch ( Exception e )
			{
				Log.Error( e, $"Exception when calling INetworkListener.{nameof( Component.INetworkListener.OnConnecting )}" );
			}
		}
	}

	/// <summary>
	/// Called on the host to decide whether to accept a <see cref="Connection"/>. If any <see cref="Component"/>
	/// that implements this returns false, the connection will be denied.
	/// </summary>
	/// <param name="channel"></param>
	/// <param name="reason">The reason to display to the client.</param>
	public override bool AcceptConnection( Connection channel, ref string reason )
	{
		foreach ( var c in Game.ActiveScene.GetAll<Component.INetworkListener>() )
		{
			if ( !c.AcceptConnection( channel, ref reason ) )
				return false;
		}

		return true;
	}

	public override void OnConnected( Connection client )
	{
		NotifyListeners( nameof( Component.INetworkListener.OnConnected ), l => l.OnConnected( client ) );
	}

	public override void OnInitialize()
	{
		if ( !Networking.IsHost )
			return;

		var scene = Game.ActiveScene;

		if ( !scene.IsValid() || scene.IsLoading )
			return;

		var sceneInformation = scene.Components.Get<SceneInformation>();
		OnLoadedScene( sceneInformation?.Title );
	}

	public override void OnJoined( Connection client )
	{
		Platform.Chat.BroadcastPlayerJoin( client );

		NotifyListeners( nameof( Component.INetworkListener.OnActive ), l => l.OnActive( client ) );
	}

	public override void OnLeave( Connection client )
	{
		DeltaSnapshots.RemoveConnection( client );

		if ( Game.ActiveScene is not null )
		{
			foreach ( var no in Game.ActiveScene.networkedObjects )
			{
				no.RemoveConnection( client.Id );
			}

			if ( Networking.IsHost )
			{
				Platform.Chat.BroadcastPlayerLeave( client );

				NotifyListeners( nameof( Component.INetworkListener.OnDisconnected ), l => l.OnDisconnected( client ) );
			}
		}

		if ( client.Id == Guid.Empty )
			return;

		// What the host does about it comes after what they sent, in the messages we hold until we're in
		if ( NetworkSystem.IsJoining )
			return;

		DoOrphanedActions( client );
	}

	public override Task BecomeHostAsync( Connection previousHost, SnapshotMsg snapshot )
	{
		return ChangeHostAsync( snapshot, true, previousHost, Connection.Local, nameof( Component.INetworkListener.OnBecameHost ), l => l.OnBecameHost( previousHost ) );
	}

	public override Task ResyncFromHostAsync( Connection previousHost, Connection newHost, SnapshotMsg snapshot )
	{
		return ChangeHostAsync( snapshot, false, previousHost, newHost, nameof( Component.INetworkListener.OnHostChanged ), l => l.OnHostChanged( previousHost, newHost ) );
	}

	/// <summary>
	/// Bring the scene in line with the new host's snapshot, forget who has seen what, tell the game.
	/// </summary>
	private async Task ChangeHostAsync( SnapshotMsg snapshot, bool hostOnlyObjects, Connection previousHost, Connection newHost, string name, Action<Component.INetworkListener> notify )
	{
		if ( Game.ActiveScene.IsValid() && !Game.ActiveScene.IsLoading )
			ApplySnapshot( Game.ActiveScene, snapshot, hostOnlyObjects, previousHost );
		else
			await SetSnapshotAsync( snapshot );

		// Another host took over while it loaded
		if ( !Networking.IsActive || !Game.ActiveScene.IsValid() || (Networking.IsHost ? newHost != Connection.Local : NetworkSystem.HostConnection != newHost) )
			return;

		ResetForNewHost( previousHost, newHost );
		NotifyListeners( name, notify );
	}

	/// <summary>
	/// Update the running scene from a snapshot instead of replacing it. Networked objects are created,
	/// updated or destroyed to match; everything local, and everything we own, is left alone so pending
	/// invokes and running code survive a host change.
	/// </summary>
	private void ApplySnapshot( Scene scene, SnapshotMsg msg, bool hostOnlyObjects, Connection previousHost )
	{
		ThreadSafe.AssertIsMainThread();
		using var snapshotScope = scene.LoadingSnapshotScope();

		Time.Now = (float)msg.Time;
		Time.NowDouble = msg.Time;
		scene.UpdateTimeFromHost( msg.Time );

		var joining = NetworkSystem?.IsJoining == true;

		var made = scene.HandoffMade;
		var destroyed = scene.HandoffDestroyed;
		var created = new List<(GameObject, ObjectCreateMsg)>();
		var spawn = new List<(GameObject, ObjectCreateMsg, (ushort Version, Guid Owner)?)>();
		var keep = new HashSet<Guid>();

		using ( SuppressDestroyMessages() )
		using ( var blobs = BlobDataSerializer.LoadFromMemory( msg.BlobData, msg.BlobSources ) )
		using ( CallbackBatch.Batch() )
		{
			if ( hostOnlyObjects && !string.IsNullOrWhiteSpace( msg.SceneData ) && JsonNode.Parse( msg.SceneData )["GameObjects"] is JsonArray roots )
			{
				MergeLocalObjects( scene, roots, null );
			}

			foreach ( var nwo in msg.NetworkObjects )
			{
				if ( nwo is not ObjectCreateMsg oc )
					continue;

				keep.Add( oc.Guid );

				var go = scene.Directory.FindByGuid( oc.Guid );

				if ( go.IsValid() )
				{
					if ( hostOnlyObjects )
					{
						blobs.Load( oc.BlobData );
						if ( JsonNode.Parse( oc.JsonData )[GameObject.JsonKeys.Children] is JsonArray children )
							MergeLocalObjects( scene, children, go );
					}

					// Ownership only moves forward, a change the host hadn't seen stays. Unless we cleared it for a
					// leaver, then the host's goes, see GameObject.ApplyOwnership
					var ownership = go._net is { FollowsHostVersion: false } net ? CompareOwnership( net, oc ) : -1;

					// The host's copy of what we own, or another peer still here owns, can be older than ours: they send
					// it to us themselves, and go on from what we have. A joiner's copy is only its join snapshot
					if ( ownership >= 0 && IsPeerStillHere( go._net.Owner, previousHost, joining ) )
					{
						go._net.ReadHostControlled( oc );
						continue;
					}

					spawn.Add( (go, oc, ownership > 0 ? (go._net.LocalSnapshotState.Version, go._net.Owner) : null) );
					continue;
				}

				// Destroyed since the host began handing off, which the snapshot can be from before. Joining, only
				// what we owned when we destroyed it: the snapshot has everyone else's
				if ( destroyed is not null && destroyed.TryGetValue( oc.Guid, out var destroyedOwner ) && (!joining || destroyedOwner == Connection.Local.Id) )
					continue;

				blobs.Load( oc.BlobData );

				go = new GameObject();
				go.Deserialize( JsonNode.Parse( oc.JsonData ).AsObject(), networkDeserializeOptionsCreate );
				created.Add( (go, oc) );
				spawn.Add( (go, oc, null) );
			}

			foreach ( var (go, oc, ownership) in spawn )
			{
				go.NetworkSpawnRemote( oc );

				if ( go._net is null )
					continue;

				if ( ownership is { } kept )
				{
					go._net.LocalSnapshotState.Version = kept.Version;
					go._net.Owner = kept.Owner;
				}
				else
				{
					// The host's word on who owns it, there's no orphan action left to follow
					go._net.FollowsHostVersion = false;

					if ( go._net.Owner != oc.Owner )
						go._net.Owner = oc.Owner;
				}
			}

			foreach ( var no in scene.networkedObjects.ToArray() )
			{
				if ( !no.GameObject.IsValid() || keep.Contains( no.GameObject.Id ) )
					continue;

				if ( made?.Contains( no.GameObject.Id ) == true && KeepsMade( no, joining ) )
					continue;

				no.GameObject.DestroyImmediate();
			}
		}

		scene.StopTrackingHandoff();
		ReadGameObjectSystems( scene, msg );
		ReapplyCreateTables( created );
	}

	/// <summary>
	/// Above 0 if our (version, owner) of it is ahead of the snapshot's, below if behind.
	/// </summary>
	static int CompareOwnership( NetworkObject net, ObjectCreateMsg oc )
	{
		var ahead = (short)(net.LocalSnapshotState.Version - oc.SnapshotVersion);
		return ahead != 0 ? ahead : net.Owner.CompareTo( oc.Owner );
	}

	bool IsPeerStillHere( Guid id, Connection previousHost, bool joining ) => id == Connection.Local.Id
		|| (!joining && id != Guid.Empty && id != NetworkSystem.HostConnection?.Id && id != previousHost?.Id && Connection.Find( id ) is not null);

	/// <summary>
	/// Made since the host began handing off, which the snapshot can be from before. The new host keeps it and does
	/// leavers' orphan actions before taking resyncs. A peer drops an orphan that goes with its owner, as the host
	/// does, and keeps the rest: the host has it or gets it from whoever made it.
	/// Joining, only what we made or own: the snapshot has the rest.
	/// </summary>
	bool KeepsMade( NetworkObject no, bool joining )
	{
		if ( joining && no.Owner != Connection.Local.Id && no.Creator != Connection.Local.Id )
			return false;

		return Networking.IsHost || !IsOrphaned( no ) || no.GameObject.Network.NetworkOrphaned != NetworkOrphaned.Destroy;
	}

	/// <summary>
	/// Its owner left and the host hasn't done the orphan action for us: we cleared the owner ourselves, or have no
	/// connection to them.
	/// </summary>
	bool IsOrphaned( NetworkObject no ) => no.Owner == Guid.Empty
		? no.FollowsHostVersion
		: no.Owner != Connection.Local.Id && NetworkSystem.FindConnection( no.Owner ) is null;

	private static readonly GameObject.DeserializeOptions _hostOnlyRefreshOptions = new() { IsRefreshing = true, IsNetworkRefresh = true, ClearAbsentFields = true, FromHost = true };

	/// <summary>
	/// Host-only objects from a handoff: create the ones we don't have, refresh the ones we share.
	/// </summary>
	internal static void MergeLocalObjects( Scene scene, JsonArray nodes, GameObject parent )
	{
		foreach ( var node in nodes )
		{
			if ( node is not JsonObject jso )
				continue;

			var existing = scene.Directory.FindByGuid( (Guid)jso[GameObject.JsonKeys.Id] );

			if ( !existing.IsValid() )
				new GameObject( parent, false ).Deserialize( jso, networkDeserializeOptionsCreate );
			else if ( existing.NetworkMode == NetworkMode.Never )
				existing.Deserialize( jso, _hostOnlyRefreshOptions );
			else if ( jso[GameObject.JsonKeys.Children] is JsonArray children )
				MergeLocalObjects( scene, children, existing );
		}
	}

	void NotifyListeners( string name, Action<Component.INetworkListener> call )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		// Callbacks can add or remove listeners. Preserve the list we started with.
		foreach ( var listener in scene.GetAll<Component.INetworkListener>().ToArray() )
		{
			if ( listener is IValid { IsValid: false } ) continue;

			try
			{
				call( listener );
			}
			catch ( Exception e )
			{
				Log.Error( e, $"Exception when calling INetworkListener.{name}" );
			}
		}
	}

	// Lifecycle callbacks may have overwritten synced values; the host's win
	static void ReapplyCreateTables( List<(GameObject go, ObjectCreateMsg msg)> created )
	{
		foreach ( var (go, msg) in created )
		{
			go._net?.ReapplyCreateTable( msg );
		}
	}

	private void ResetForNewHost( Connection previousHost, Connection newHost )
	{
		var scene = Game.ActiveScene;

		if ( scene.IsValid() )
		{
			foreach ( var system in scene.GetSystems() )
			{
				system.LocalSnapshotState.ClearConnections();
			}

			foreach ( var no in scene.networkedObjects )
			{
				no.OnHostChanged( previousHost, newHost );
			}
		}

		foreach ( var connection in Connection.All )
		{
			connection.Input.Clear();
		}

		DeltaSnapshots?.Reset();
		Input.ResetNetworkInput();
		UserCommand.Reset();
	}

	internal void DoOrphanedActions( Connection connection )
	{
		Game.ActiveScene?.DoOrphanedActions( connection );
	}

	/// <summary>
	/// Orphans of owners who left while the host handed off: the snapshot can still have them as the owner, or we
	/// cleared it as a client and the old host never did its part.
	/// </summary>
	internal void DoOrphanedActionsOfLeavers()
	{
		var objects = Game.ActiveScene?.networkedObjects
			.Where( IsOrphaned )
			.ToArray();

		foreach ( var o in objects ?? [] )
		{
			o.DoOrphanedAction();
		}
	}

	public override IDisposable Push()
	{
		return Game.ActiveScene is null ? null : Game.ActiveScene.Push();
	}

	/// <summary>
	/// Allocation-free version of <see cref="Push"/>.
	/// </summary>
	internal ScenePushScope PushScope() => new( Game.ActiveScene );

	private void OnObjectDestroyDescendant( ObjectDestroyDescendantMsg message, Connection source )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var go = scene.Directory.FindByGuid( message.Guid );
		if ( !go.IsValid() ) return;

		var root = go.Network.RootGameObject;
		if ( !root.IsValid() ) return;

		if ( root._net is null )
		{
			Log.Warning( $"ObjectDestroyDescendant: Object {root} is not networked" );
			return;
		}

		// Only the owner or the host can do this.
		if ( !root._net.HasControl( source ) && !source.IsHost )
			return;

		go.Destroy();
	}

	private void OnObjectDestroyComponent( ObjectDestroyComponentMsg message, Connection source )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var component = scene.Directory.FindComponentByGuid( message.Guid );
		if ( component == null ) return;

		var root = component.Network.RootGameObject;
		if ( !root.IsValid() ) return;

		if ( root._net is null )
		{
			Log.Warning( $"ObjectDestroyComponent: Object {root} is not networked" );
			return;
		}

		// Only the owner or the host can do this.
		if ( !root._net.HasControl( source ) && !source.IsHost )
			return;

		component.Destroy();
	}

	private void OnObjectRefreshAck( ObjectRefreshMsgAck message, Connection source )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var obj = scene.Directory.FindByGuid( message.Guid );
		if ( obj is null ) return;

		if ( obj._net is null )
		{
			Log.Warning( $"ObjectRefreshAck: Object {obj} is not networked" );
			return;
		}

		DeltaSnapshots.ClearNetworkObject( obj._net );
	}

	private void OnObjectRefreshDescendant( ObjectRefreshDescendantMsg message, Connection source )
	{
		// Is this a request from someone? If so, check if they can refresh objects.
		if ( source is not null && !source.CanRefreshObjects )
			return;

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var parentObject = scene.Directory.FindByGuid( message.ParentId );
		if ( !parentObject.IsValid() )
		{
			UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
			return;
		}

		// The parent might not be under the root the refresh was sent for, like an object only we put somewhere else.
		var root = parentObject.Network.RootGameObject;
		if ( !root.IsValid() || root._net is null || root.Id != DeltaSnapshotSystem.ReadObjectId( message.Snapshot ) )
		{
			UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
			return;
		}

		// Only the owner or the host can do this.
		if ( !root._net.HasControl( source ) && !source.IsHost )
			return;

		var gameObjectJson = JsonNode.Parse( message.JsonData ).AsObject();

		if ( !gameObjectJson.TryGetPropertyValue( GameObject.JsonKeys.Id, out var childId ) )
			return;

		var gameObject = scene.Directory.FindByGuid( childId.GetValue<Guid>() );

		var fromHost = source.IsHost;

		// The checked root's control doesn't extend to objects outside it, or to networked objects nested in it
		if ( !fromHost && gameObject.IsValid() && (gameObject == root || !gameObject.IsAncestor( root ) || gameObject.FindNetworkRoot() != root) )
			return;

		if ( !gameObject.IsValid() )
		{
			if ( !fromHost && !GameObject.ClientCanNest( parentObject, null ) )
			{
				source.WarnDropped( $"an object under {parentObject} would be more than {GameObject.MaxClientDepth} deep" );
				UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
				return;
			}

			gameObject = new GameObject( parentObject, false );
		}
		else if ( gameObject != parentObject )
		{
			gameObject.SetParentFromNetwork( parentObject, source: source );
		}

		if ( source is not null && !source.IsHost )
		{
			gameObject.PreserveFromHostSyncMembers( gameObjectJson );
		}

		using ( BlobDataSerializer.LoadFromMemory( message.BlobData ) )
		using ( var _ = CallbackBatch.Batch() )
		{
			gameObject?.Deserialize( gameObjectJson, new GameObject.DeserializeOptions
			{
				IsNetworkRefresh = true,
				IsRefreshing = true,
				ClearAbsentFields = true,
				FromHost = fromHost
			} );
		}

		root._net.UpdateFromRefresh( source, message.TableData, message.Snapshot );
	}

	private void OnObjectRefreshComponent( ObjectRefreshComponentMsg message, Connection source )
	{
		// Is this a request from someone? If so, check if they can refresh objects.
		if ( source is not null && !source.CanRefreshObjects )
			return;

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var gameObject = scene.Directory.FindByGuid( message.GameObjectId );

		if ( !gameObject.IsValid() )
		{
			UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
			return;
		}

		// The object might not be under the root the refresh was sent for, like an object only we put somewhere else.
		var root = gameObject.Network.RootGameObject;
		if ( !root.IsValid() || root._net is null || root.Id != DeltaSnapshotSystem.ReadObjectId( message.Snapshot ) )
		{
			UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
			return;
		}

		// Only the owner or the host can do this.
		if ( !root._net.HasControl( source ) && !source.IsHost )
			return;

		var componentJson = JsonNode.Parse( message.JsonData ).AsObject();

		if ( !componentJson.TryGetPropertyValue( Component.JsonKeys.Id, out var componentId ) )
			return;

		var component = scene.Directory.FindComponentByGuid( componentId.GetValue<Guid>() );

		if ( !component.IsValid() )
		{
			var componentTypeName = componentJson.GetPropertyValue( Component.JsonKeys.Type, "" );
			var componentType = GlobalContext.Current.TypeLibrary.GetType<Component>( componentTypeName, true );

			if ( componentType is null || componentType.TargetType.IsAbstract )
			{
				Log.Warning( $"TypeLibrary couldn't find {nameof( Component )} type {componentTypeName}" );
				UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
				return;
			}

			try
			{
				component = gameObject.Components.Create( componentType, false );
			}
			catch ( Exception e )
			{
				Log.Error( e );
				UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
				return;
			}
		}
		else if ( component.GameObject != gameObject )
		{
			UpdateFromUnappliedRefresh( scene, source, message.TableData, message.Snapshot );
			return;
		}

		if ( source is not null && !source.IsHost )
		{
			component.PreserveFromHostSyncMembers( componentJson );
		}

		using ( BlobDataSerializer.LoadFromMemory( message.BlobData ) )
		using ( CallbackBatch.Batch() )
		{
			component?.DeserializeInternal( componentJson, true );
			component?.PostDeserialize();
		}

		root._net.UpdateFromRefresh( source, message.TableData, message.Snapshot );
	}

	/// <summary>
	/// A refresh we can't apply, like one naming an object only its sender has, still has to move its root object
	/// to the version it was sent at. Every snapshot sent after it would be turned away for good otherwise. Its
	/// snapshot is the root's, so that's applied too.
	/// </summary>
	private static void UpdateFromUnappliedRefresh( Scene scene, Connection source, byte[] tableData, byte[] snapshotData )
	{
		var root = scene.Directory.FindByGuid( DeltaSnapshotSystem.ReadObjectId( snapshotData ) );
		if ( root?._net is null ) return;

		if ( !root._net.HasControl( source ) && !source.IsHost )
			return;

		root._net.UpdateFromRefresh( source, tableData, snapshotData );
	}


	private void OnObjectRefresh( ObjectRefreshMsg message, Connection source )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Refresh, message );
		NetworkDebugSystem.Current?.Track( "OnObjectRefresh", message );

		// Is this a request from someone?
		if ( source is not null && !source.CanRefreshObjects )
			return;

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		var obj = scene.Directory.FindByGuid( message.Guid );
		if ( obj is null ) return;

		if ( obj._net is null )
		{
			Log.Warning( $"ObjectRefresh: Object {obj} is not networked" );
			return;
		}

		if ( obj._net.IsUnowned )
		{
			// If we're unowned and the source is not the host, we can't refresh.
			if ( !source.IsHost )
				return;
		}
		else
		{
			// If the source is not the owner and not the host, we can't refresh.
			if ( !source.IsHost && obj._net.Owner != source.Id )
				return;
		}

		obj._net.OnRefreshMessage( source, message );
	}

	private void OnObjectCreateBatch( ObjectCreateBatchMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Spawn, message );
		NetworkDebugSystem.Current?.Track( "OnObjectCreateBatch", message );

		// If we haven't even loaded a scene yet, this message was not sent in order (we don't even have the snapshot yet.)
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		// Is this a request from someone?
		if ( source is not null && !source.CanSpawnObjects )
			return;

		var created = new List<(GameObject, ObjectCreateMsg)>();

		// Keep all blob data alive until CallbackBatch has flushed.
		using var blobs = BlobDataSerializer.LoadFromMemory( [] );

		using ( CallbackBatch.Batch() )
		{
			foreach ( var msg in message.CreateMsgs )
			{
				// Don't let clients claim ownership or creation on behalf of other connections
				if ( source is not null && !source.IsHost && (msg.Owner != source.Id || msg.Creator != source.Id) )
					continue;

				// Drop a create for an id we already have rather than spawning a duplicate under a reassigned GUID.
				if ( scene.Directory.FindByGuid( msg.Guid ).IsValid() )
				{
					Log.Warning( $"Ignoring batched ObjectCreateMsg for {msg.Guid} from {source}: an object with that id already exists." );
					continue;
				}

				// Fold this object's blobs into the shared scope.
				blobs.Load( msg.BlobData );

				var go = new GameObject();
				go.Deserialize( JsonNode.Parse( msg.JsonData ).AsObject(), networkDeserializeOptionsCreate );
				go.NetworkSpawnRemote( msg, source );

				created.Add( (go, msg) );
			}
		}

		ReapplyCreateTables( created );
	}

	private void OnObjectCreate( ObjectCreateMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Spawn, message );
		NetworkDebugSystem.Current?.Track( "OnObjectCreate", message );

		// If we haven't even loaded a scene yet, this message was not sent in order (we don't even have the snapshot yet.)
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		// Is this a request from someone?
		if ( source is not null && !source.CanSpawnObjects )
			return;

		// Don't let clients claim ownership or creation on behalf of other connections
		if ( source is not null && !source.IsHost && (message.Owner != source.Id || message.Creator != source.Id) )
			return;

		// We already have an object with this id. Spawning another would create a duplicate and then
		// silently reassign its GUID, turning a single stray create into an endless duplicate generator.
		if ( scene.Directory.FindByGuid( message.Guid ).IsValid() )
		{
			Log.Warning( $"Ignoring ObjectCreateMsg for {message.Guid} from {source}: an object with that id already exists." );
			return;
		}

		var go = new GameObject();

		using ( BlobDataSerializer.LoadFromMemory( message.BlobData ) )
		using ( CallbackBatch.Batch() )
		{
			go.Deserialize( JsonNode.Parse( message.JsonData ).AsObject(), networkDeserializeOptionsCreate );
			go.NetworkSpawnRemote( message, source );
		}

		go._net?.ReapplyCreateTable( message );
	}

	private void OnNetworkTableChanges( SceneNetworkTableMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.SyncVars, message );

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var system = scene.Directory.FindSystemByGuid( message.Guid );
		if ( system is null )
			return;

		// Can we receive network table changes from this source?
		if ( !source.IsHost )
			return;

		system.ReadDataTable( message.TableData );
	}

	private void OnNetworkTableChanges( ObjectNetworkTableMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.SyncVars, message );

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var obj = scene.Directory.FindByGuid( message.Guid );
		if ( obj is null )
			return;

		if ( obj._net is null )
		{
			Log.Warning( $"ObjectNetworkTable: Object {obj} is not networked" );
			return;
		}

		// Can we receive network table changes from this source?
		if ( !source.IsHost && source.Id != obj._net.Owner )
			return;

		obj._net.OnNetworkTableMessage( message, source );
	}

	private void OnObjectDetach( ObjectDetachMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Track( "OnObjectDetach", message );

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var obj = scene.Directory.FindByGuid( message.Guid );
		if ( obj is null )
			return;

		if ( obj._net is null )
		{
			// We can't just destroy arbitrary game objects.
			Log.Warning( $"OnObjectDetach: Object {obj} is not networked" );
			return;
		}

		if ( !source.IsHost )
		{
			Log.Warning( $"OnObjectDetach: Only the host can detach networked objects. {source.Name} attempted to detach {obj.Name}." );
			return;
		}

		obj.DetachFromNetwork();
		obj.NetworkMode = message.Mode;
	}

	private void OnObjectDestroy( ObjectDestroyMsg message, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Track( "OnObjectDestroy", message );

		var scene = Game.ActiveScene;
		if ( !scene.IsValid() )
			return;

		var obj = scene.Directory.FindByGuid( message.Guid );
		if ( obj is null )
			return;

		if ( obj._net is null )
		{
			// We can't just destroy arbitrary game objects.
			Log.Warning( $"ObjectDestroy: Object {obj} is not networked" );
			return;
		}

		if ( obj._net.IsUnowned )
		{
			// If we're unowned and the source is not the host, we can't destroy.
			if ( !source.IsHost )
			{
				Log.Warning( $"ObjectDestroy: Only the host can destroy unowned networked objects. {source.Name} attempted to destroy {obj.Name}." );
				return;
			}
		}
		else
		{
			// If the source is not the owner and not the host, we can't destroy.
			if ( !source.IsHost && obj._net.Owner != source.Id )
			{
				Log.Warning( $"ObjectDestroy: {source.Name} attempted to destroy {obj.Name} but is not the owner. Owner is {obj._net.Owner}." );
				return;
			}

			// If the source is the owner but not the host, check if they have permission to destroy.
			if ( !source.IsHost && !source.CanDestroyObjects )
			{
				Log.Warning( $"ObjectDestroy: {source.Name} attempted to destroy {obj.Name} but does not have CanDestroyObjects permission enabled." );
				return;
			}
		}

		obj._net.OnNetworkDestroy();
	}

	/// <summary>
	/// A heartbeat has been received from the host. We should make sure our times are in sync.
	/// </summary>
	internal override void OnHeartbeat( double serverGameTime )
	{
		Game.ActiveScene?.UpdateTimeFromHost( serverGameTime );
	}

	/// <summary>
	/// We've received a cull state change for a networked object.
	/// </summary>
	internal override void OnCullStateChangeMessage( ByteStream bs, Connection source )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Culling, bs.Length );

		var objectId = bs.Read<Guid>();
		var isCulled = bs.Read<bool>();

		var go = scene.Directory.FindByGuid( objectId );
		if ( !go.IsValid() ) return;

		if ( go.IsNetworkCulled == isCulled )
			return;

		var ownerId = go.Network.OwnerId;
		var isOwner = (source.Id == ownerId) || (ownerId == Guid.Empty && source.IsHost);

		if ( !isOwner )
			return;

		go.IsNetworkCulled = isCulled;
		go.UpdateNetworkCulledState();
	}

	/// <summary>
	/// A delta snapshot message has been received from another connection.
	/// </summary>
	internal override void OnDeltaSnapshotMessage( InternalMessageType type, ByteStream bs, Connection source )
	{
		// Acknowledgements measure the round trip, against a clock that's otherwise only updated when we send
		DeltaSnapshots.UpdateTime();

		if ( type == InternalMessageType.DeltaSnapshot )
		{
			NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.SyncVars, bs.Length );
			DeltaSnapshots.OnDeltaSnapshot( source, bs );
		}
		else if ( type == InternalMessageType.DeltaSnapshotAck )
		{
			DeltaSnapshots.OnDeltaSnapshotAck( source, bs );
		}
		else if ( type == InternalMessageType.DeltaSnapshotCluster )
		{
			NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.SyncVars, bs.Length );
			DeltaSnapshots.OnDeltaSnapshotCluster( source, bs );
		}
		else if ( type == InternalMessageType.DeltaSnapshotClusterAck )
		{
			DeltaSnapshots.OnDeltaSnapshotClusterAck( source, bs );
		}
	}
}

/// <summary>
/// When a client has sent an acknowledgement that they've received a refresh message for
/// a networked object.
/// </summary>
[Expose]
struct ObjectRefreshMsgAck
{
	public Guid Guid { get; set; }
}

/// <summary>
/// When a <see cref="Component"/> in the hierarchy of a networked object has
/// been destroyed.
/// </summary>
[Expose]
struct ObjectDestroyComponentMsg
{
	public Guid Guid { get; set; }
}

/// <summary>
/// When a <see cref="GameObject"/> in the hierarchy of a networked object has
/// been destroyed.
/// </summary>
[Expose]
struct ObjectDestroyDescendantMsg
{
	public Guid Guid { get; set; }
}

/// <summary>
/// When a <see cref="GameObject"/> in the hierarchy of a networked object has
/// been added or changed.
/// </summary>
[Expose]
struct ObjectRefreshDescendantMsg
{
	public byte[] JsonData { get; set; }
	public byte[] BlobData { get; set; }
	public byte[] TableData { get; set; }
	public byte[] Snapshot { get; set; }
	public Guid ParentId { get; set; }
	public Guid GameObjectId { get; set; }
}

/// <summary>
/// When a <see cref="Component"/> in the hierarchy of a networked object has
/// been added or changed.
/// </summary>
[Expose]
struct ObjectRefreshComponentMsg
{
	public byte[] JsonData { get; set; }
	public byte[] BlobData { get; set; }
	public byte[] TableData { get; set; }
	public byte[] Snapshot { get; set; }
	public Guid GameObjectId { get; set; }
}

/// <summary>
/// When a networked object has been refreshed. This is a full update message for that
/// networked object. Any new GameObjects or Components in the hierarchy will be
/// created and existing ones will be updated.
/// </summary>
[Expose]
struct ObjectRefreshMsg
{
	public byte[] JsonData { get; set; }
	public byte[] BlobData { get; set; }
	public byte[] TableData { get; set; }
	public byte[] Snapshot { get; set; }
	public Guid Parent { get; set; }
	public Guid Guid { get; set; }
}

[Expose]
[BytePack.AppendOnly]
struct LoadSceneBeginMsg
{
	public string Target { get; set; }
	public Guid SceneId { get; set; }
	public Guid Id { get; set; }
}

[Expose]
struct LoadSceneRequestSnapshotMsg
{
	public Guid SceneId { get; set; }
	public Guid Id { get; set; }
}

[Expose]
[BytePack.AppendOnly]
struct LoadSceneSnapshotMsg
{
	public SnapshotMsg Snapshot { get; set; }
	public List<string> MountedVPKs { get; set; }
	public string Map { get; set; }
	public Guid SceneId { get; set; }
	public Guid Id { get; set; }
}

[Expose]
struct SceneLoadedMsg
{
	public Guid SceneId { get; set; }
	public Guid Id { get; set; }
}

[Expose]
struct ObjectCreateBatchMsg
{
	public ObjectCreateMsg[] CreateMsgs { get; set; }
}

[Expose]
struct ObjectCreateMsg
{
	public ushort SnapshotVersion { get; set; }
	public byte[] JsonData { get; set; }
	public byte[] BlobData { get; set; }
	public Transform Transform { get; set; }
	public Guid Guid { get; set; }
	public Guid Creator { get; set; }
	public Guid Parent { get; set; }
	public Guid Owner { get; set; }
	public byte[] TableData { get; set; }
	public bool Enabled { get; set; }
}

[Expose]
struct ObjectNetworkTableMsg
{
	public Guid Guid { get; set; }
	public byte[] TableData { get; set; }
}

[Expose]
struct SceneNetworkTableMsg
{
	public Guid Guid { get; set; }
	public byte[] TableData { get; set; }
}

[Expose]
struct ObjectDetachMsg
{
	public NetworkMode Mode { get; set; }
	public Guid Guid { get; set; }
}

[Expose]
struct ObjectDestroyMsg
{
	public Guid Guid { get; set; }
}
