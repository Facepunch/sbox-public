using Sandbox.Network;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NumericVector3 = System.Numerics.Vector3;

namespace Sandbox;

public partial class Scene : GameObject
{
	static readonly ProfileScope CpuNetworkUpdate = new( "Scene.NetworkUpdate" );
	static readonly ProfileScope CpuNetworkSnapshots = new( "Scene.NetworkSnapshots" );
	static readonly ProfileScope CpuNetworkProbeChanges = new( "Networking.ProbeChanges" );
	static readonly ProfileScope CpuNetworkSendSnapshots = new( "Networking.BuildAndSendSnapshots" );

	[Obsolete( "The server sets the rate with the net_update_rate convar" )]
	public float NetworkFrequency { get; set; }

	/// <summary>
	/// Seconds between network updates: one divided by the server's <c>net_update_rate</c>.
	/// </summary>
	public float NetworkRate => 1.0f / Networking.UpdateRate;

	internal readonly HashSet<NetworkObject> networkedObjects = new();
	internal readonly List<NetworkObject> _dirtyNetworkObjects = new();
	internal readonly List<NetworkObject> _awakeNetworkObjects = new();
	private readonly List<NetworkObject> _networkProbeBuffer = new();
	private readonly ConcurrentQueue<NetworkObject> _workerThreadNetworkWakes = new();

	private readonly HashSet<NetworkObject> _cullNetworkObjects = new();
	private readonly Dictionary<Guid, HashSet<NetworkObject>> _networkObjectsByOwner = new();
	private HashSet<NetworkObject> _spareOwnerSet;

	/// <summary>
	/// Cumulative counts of the work done to find visibility changes on sleeping network objects.
	/// </summary>
	internal struct NetworkProbeStats
	{
		public long Ticks;
		public long VisibilityProbes;
		public long ProbeWakes;
	}

	internal NetworkProbeStats NetworkProbeTotals;

	internal void MarkNetworkObjectDirty( NetworkObject obj )
	{
		if ( obj.IsDirty ) return;
		obj.IsDirty = true;
		(obj.KeepsAwake ? _awakeNetworkObjects : _dirtyNetworkObjects).Add( obj );
	}

	internal void MoveNetworkObjectPendingList( NetworkObject obj )
	{
		var from = obj.KeepsAwake ? _dirtyNetworkObjects : _awakeNetworkObjects;
		var to = obj.KeepsAwake ? _awakeNetworkObjects : _dirtyNetworkObjects;
		if ( from.Remove( obj ) )
			to.Add( obj );
	}

	/// <summary>
	/// Wake an object from a worker thread. The pending set belongs to the main thread, so this is applied
	/// at the start of the next network update and before end-of-frame snapshot capture.
	/// </summary>
	internal void QueueWorkerThreadNetworkWake( NetworkObject obj ) => _workerThreadNetworkWakes.Enqueue( obj );

	private void DrainWorkerThreadNetworkWakes()
	{
		while ( _workerThreadNetworkWakes.TryDequeue( out var woken ) )
			woken.MarkDirty();
	}

	/// <summary>
	/// Networked objects made and destroyed here since a host began handing off, null when not tracking. The new
	/// host's snapshot of the scene can be from before them. Destroyed ones with who owned them then.
	/// </summary>
	internal HashSet<Guid> HandoffMade { get; private set; }
	internal Dictionary<Guid, Guid> HandoffDestroyed { get; private set; }

	internal void TrackHandoff()
	{
		HandoffMade ??= new();
		HandoffDestroyed ??= new();
	}

	internal void StopTrackingHandoff()
	{
		HandoffMade = null;
		HandoffDestroyed = null;
	}

	internal void RegisterNetworkedObject( NetworkObject obj )
	{
		if ( HandoffMade is not null )
		{
			HandoffMade.Add( obj.GameObject.Id );
			HandoffDestroyed.Remove( obj.GameObject.Id );
		}

		networkedObjects.Add( obj );
		UpdateNetworkObjectOwner( obj );
		UpdateNetworkCullRegistration( obj );
		MarkNetworkObjectDirty( obj );
	}

	/// <summary>
	/// The registered networked objects owned by this connection, or null if it owns none
	/// </summary>
	internal HashSet<NetworkObject> GetNetworkObjectsOwnedBy( Guid owner ) => _networkObjectsByOwner.GetValueOrDefault( owner );

	/// <summary>
	/// Move a networked object from its previous owner's set to its current one, if it's registered.
	/// The last emptied set is reused, so handing a lone prop back and forth doesn't allocate.
	/// </summary>
	internal void UpdateNetworkObjectOwner( NetworkObject obj, Guid previousOwner = default )
	{
		if ( _networkObjectsByOwner.TryGetValue( previousOwner, out var previous ) && previous.Remove( obj ) && previous.Count == 0 )
		{
			_networkObjectsByOwner.Remove( previousOwner );
			_spareOwnerSet = previous;
		}

		if ( obj.Owner == Guid.Empty || !networkedObjects.Contains( obj ) ) return;

		ref var set = ref CollectionsMarshal.GetValueRefOrAddDefault( _networkObjectsByOwner, obj.Owner, out _ );
		if ( set is null )
		{
			set = _spareOwnerSet ?? new();
			_spareOwnerSet = null;
		}

		set.Add( obj );
	}

	internal void UpdateNetworkCullRegistration( NetworkObject obj )
	{
		if ( networkedObjects.Contains( obj ) && !obj.GameObject.Network.AlwaysTransmit )
			_cullNetworkObjects.Add( obj );
		else
			_cullNetworkObjects.Remove( obj );
	}

	/// <summary>
	/// Send the changes to synced collections that are waiting for the next update. A snapshot taken after has them,
	/// and the peer it's for would otherwise get them again after it.
	/// </summary>
	internal void SendPendingCollectionChanges()
	{
		foreach ( var obj in networkedObjects )
		{
			if ( obj.IsProxy && !Networking.IsHost )
				continue;

			((IDeltaSnapshot)obj).SendNetworkUpdate( true );
		}

		if ( !Networking.IsHost )
			return;

		foreach ( var gameObjectSystem in systems.Values )
		{
			if ( gameObjectSystem.HasSyncProperties )
				((IDeltaSnapshot)gameObjectSystem).SendNetworkUpdate( true );
		}
	}

	internal void UnregisterNetworkObject( NetworkObject obj )
	{
		// When a network object is removed, we can clean up any snapshot data.
		var system = SceneNetworkSystem.Instance;
		system?.DeltaSnapshots?.RemoveNetworkObject( obj );

		if ( HandoffDestroyed is not null && networkedObjects.Remove( obj ) )
		{
			HandoffDestroyed[obj.GameObject.Id] = obj.Owner;
			HandoffMade.Remove( obj.GameObject.Id );
		}

		networkedObjects.Remove( obj );
		UpdateNetworkObjectOwner( obj, obj.Owner );
		_cullNetworkObjects.Remove( obj );
		obj.IsDirty = false;
	}

	internal double _nextNetworkUpdate;

	/// <summary>
	/// Return the session due to send a client tick and snapshots this frame, or null between updates and in a nested tick.
	/// Retire destroyed pending objects even when no network system is active.
	/// </summary>
	internal SceneNetworkSystem SceneNetworkUpdate()
	{
		using var cpu = CpuNetworkUpdate.Start();
		Networking.RefreshUpdateRate();
		DrainWorkerThreadNetworkWakes();

		_networkMapInstanceCache.Clear();
		GetAll( _networkMapInstanceCache );

		// In a nested tick our camera isn't the player's view, and nobody has our objects
		if ( SceneNetworkSystem.Instance is not { } system || _isNestedTick )
		{
			_dirtyNetworkObjects.RemoveAll( static obj => !obj.IsValid );
			_awakeNetworkObjects.RemoveAll( static obj => !obj.IsValid );
			return null;
		}

		// The host culls what it sends by the maps' visibility: have it read before the first client needs it
		if ( Networking.IsHost )
		{
			for ( var i = 0; i < _networkMapInstanceCache.Count; i++ )
				_networkMapInstanceCache[i].GetNetworkMap()?.PrefetchVisibility();
		}

		var now = RealTime.NowDouble;
		if ( now < _nextNetworkUpdate )
			return null;

		// Kept on a schedule, waiting a full interval from whichever frame we got to would send less often than asked
		_nextNetworkUpdate += NetworkRate;
		if ( _nextNetworkUpdate <= now )
			_nextNetworkUpdate = now + NetworkRate;

		return system;
	}

	/// <summary>
	/// Send snapshots once this frame's fixed update and update have run, so they carry this frame's state.
	/// </summary>
	internal void SceneNetworkSnapshots( SceneNetworkSystem system )
	{
		using var cpu = CpuNetworkSnapshots.Start();

		// Animation workers can wake sleeping objects after SceneNetworkUpdate has run.
		DrainWorkerThreadNetworkWakes();

		system.DeltaSnapshots.UpdateTime();

		// The array is only rebuilt when the connections change
		system.CollectConnections( _sendConnectionList, Connection.ChannelState.Connected );
		if ( !CollectionsMarshal.AsSpan( _sendConnectionList ).SequenceEqual( _sendConnections ) )
		{
			var hasNewConnection = false;
			foreach ( var connection in _sendConnectionList )
			{
				if ( Array.IndexOf( _sendConnections, connection ) >= 0 )
					continue;

				hasNewConnection = true;
				break;
			}

			_sendConnections = _sendConnectionList.ToArray();

			// New peers need a baseline and may change who controls polled entries.
			if ( hasNewConnection )
			{
				foreach ( var obj in networkedObjects )
				{
					obj.RefreshKeepsAwake();
					obj.MarkDirty();
				}
			}
		}

		// The probe and send loops test many objects against the same connection and map origin.
		_networkVisibilityThread = Environment.CurrentManagedThreadId;
		try
		{
			using ( CpuNetworkProbeChanges.Start() ) ProbeCleanNetworkObjects( _sendConnections );

			// Partition objects into dirty (pending changes) and clean (fully ACK'd).
			// Dirty objects are processed first so they end up in earlier clusters,
			// which are less likely to be delayed under network congestion.
			_snapshotObjects.Clear();
			_cleanSnapshotObjects.Clear();

			PartitionSnapshotObjects( _dirtyNetworkObjects );
			PartitionSnapshotObjects( _awakeNetworkObjects );

			_snapshotObjects.AddRange( _cleanSnapshotObjects );

			// If we're the host, include any GameObjectSystems.
			if ( Networking.IsHost )
			{
				foreach ( var gameObjectSystem in systems.Values )
				{
					if ( gameObjectSystem.HasSyncProperties )
						_snapshotObjects.Add( gameObjectSystem );
				}
			}

			using ( CpuNetworkSendSnapshots.Start() ) system.DeltaSnapshots.Send( CollectionsMarshal.AsSpan( _snapshotObjects ), _sendConnections );
		}
		finally
		{
			_networkVisibilityThread = 0;
			foreach ( var row in _networkVisibilityRows.Values )
				ArrayPool<uint>.Shared.Return( row.Words );
			_networkVisibilityRows.Clear();
		}

		RetireSettledNetworkObjects( Time.NowDouble );

		system.DeltaSnapshots.Tick();
	}

	private void PartitionSnapshotObjects( List<NetworkObject> objects )
	{
		// Always-awake objects skip post-send cleanup, so prune destroyed objects here.
		var kept = 0;
		for ( var i = 0; i < objects.Count; i++ )
		{
			var obj = objects[i];
			if ( !obj.IsValid )
			{
				obj.IsDirty = false;
				continue;
			}

			if ( kept != i )
				objects[kept] = obj;
			kept++;

			if ( obj.LocalSnapshotState.AckedByConnections < 0 )
				_snapshotObjects.Add( obj );
			else
				_cleanSnapshotObjects.Add( obj );
		}

		objects.RemoveRange( kept, objects.Count - kept );
	}

	/// <summary>
	/// Drop destroyed, dormant and fully acknowledged objects from the pending set, keeping send order.
	/// </summary>
	private void RetireSettledNetworkObjects( double now )
	{
		var kept = 0;
		for ( var i = 0; i < _dirtyNetworkObjects.Count; i++ )
		{
			var obj = _dirtyNetworkObjects[i];
			if ( obj.IsValid && !obj.IsDeltaDormant && (!obj.IsFullyUpdated || !obj.CanSleepAt( now )) )
			{
				_dirtyNetworkObjects[kept++] = obj;
				continue;
			}

			obj.IsDirty = false;
		}

		_dirtyNetworkObjects.RemoveRange( kept, _dirtyNetworkObjects.Count - kept );
	}

	private void ProbeCleanNetworkObjects( Connection[] connections )
	{
		// Cull state callbacks can spawn or destroy objects, so never enumerate the live registration set here.
		_networkProbeBuffer.Clear();
		foreach ( var obj in _cullNetworkObjects )
		{
			if ( !obj.IsDirty )
				_networkProbeBuffer.Add( obj );
		}

		ref var stats = ref NetworkProbeTotals;
		stats.Ticks++;

		foreach ( var obj in _networkProbeBuffer )
		{
			if ( !obj.IsValid || !obj.CanProbeVisibility )
				continue;

			stats.VisibilityProbes++;
			if ( obj.ProbeVisibility( connections ) )
				stats.ProbeWakes++;
		}

		_networkProbeBuffer.Clear();
	}

	/// <summary>
	/// Create messages for what <paramref name="source"/> should see; null source means everything.
	/// </summary>
	internal void SerializeNetworkObjects( Connection source, List<object> collection, bool includeLocalObjects = false, SnapshotCapture capture = null )
	{
		var included = new HashSet<NetworkObject>();

		// They drop what we sent before their snapshot, so start them over: what it leaves out gets its create once visible
		if ( source is not null )
		{
			foreach ( var target in networkedObjects )
				target.RemoveConnection( source.Id );
		}

		foreach ( var target in networkedObjects )
		{
			if ( !target.CanSerializeCreate( includeLocalObjects ) )
				continue;

			// Filter on the root's real visibility, not ShouldTransmit which is stale for a fresh join.
			var root = target.RootNetworkObject;
			if ( source is null || target.ShouldIncludeInSnapshot( source )
				|| (root != target && (root?.ShouldIncludeInSnapshot( source ) ?? false)) )
			{
				AddWithAncestors( source, target, included, collection, includeLocalObjects, capture );
			}
		}

		if ( source is null )
			return;

		// No deltas for what they don't have until they can see it
		foreach ( var target in networkedObjects )
		{
			if ( !included.Contains( target ) && target.CanSerializeCreate( includeLocalObjects ) )
				target.CullUntilVisible( source );
		}
	}

	/// <summary>
	/// Emit the create message for <paramref name="target"/> and every networked ancestor above it,
	/// each at most once. A networked child must never be sent without its parent chain.
	/// </summary>
	internal void AddWithAncestors( Connection source, NetworkObject target, HashSet<NetworkObject> included, List<object> collection, bool includeLocalObjects, SnapshotCapture capture = null )
	{
		var current = target;
		while ( current is not null )
		{
			if ( !current.CanSerializeCreate( includeLocalObjects ) )
				break;

			if ( !included.Add( current ) )
				break;

			collection.Add( current.GetCreateMessage( includeLocalObjects, capture ) );

			if ( source is not null )
				current.MarkCreateMessageSent( source );

			current = current.GameObject.Parent?._net;
		}
	}

	/// <summary>
	/// Do appropriate actions based on the <see cref="NetworkOrphaned"/> mode for all networked objects owned by a specific connection.
	/// </summary>
	internal void DoOrphanedActions( Connection connection )
	{
		var objects = networkedObjects.Where( n => n.Owner == connection.Id ).ToArray();

		foreach ( var o in objects )
		{
			o.DoOrphanedAction();
		}
	}

	/// <summary>
	/// Send all of our visibility origins to other clients. These are points we can observe from, which helps
	/// to determine the visibility of network objects and sends a user command.
	/// </summary>
	internal void SendClientTick( SceneNetworkSystem system )
	{
		var localConnection = Connection.Local;

		// Conna: in the future we might support multiple visibility origins. For now though, we'll just
		// use the main camera position as our primary viewing source.
		if ( localConnection.VisibilityOrigins.Length == 0 )
			localConnection.VisibilityOrigins = new Vector3[1];

		localConnection.VisibilityOrigins[0] = Camera?.WorldPosition ?? default;

		var userCommand = UserCommand.Create();
		localConnection.BuildUserCommand( ref userCommand );

		// Everyone we're connected to gets our visibility origins, the host also gets our user command. The message for
		// everyone else is the same, so it's encoded once.
		NetPacket shared = null;

		system.CollectConnections( _clientTickConnections, Connection.ChannelState.Snapshot );

		foreach ( var connection in _clientTickConnections )
		{
			// Not to peers behind the host: only the host gets to know where everyone looks from
			if ( connection is MockConnection )
				continue;

			if ( connection.IsHost )
			{
				var msg = WriteClientTick( localConnection );
				userCommand.Serialize( ref msg );
				connection.SendStream( msg, NetFlags.UnreliableNoDelay );
				msg.Dispose();
				continue;
			}

			if ( shared is null )
			{
				var msg = WriteClientTick( localConnection );
				shared = Connection.EncodePacket( msg );
				msg.Dispose();
			}

			connection.Send( shared, NetFlags.UnreliableNoDelay );
		}

		shared?.Release();
	}

	static ByteStream WriteClientTick( Connection localConnection )
	{
		var msg = ByteStream.Create( 256 );
		msg.Write( InternalMessageType.ClientTick );
		msg.Write( (char)localConnection.VisibilityOrigins.Length );

		for ( var i = 0; i < localConnection.VisibilityOrigins.Length; i++ )
		{
			var source = localConnection.VisibilityOrigins[i];
			msg.Write( source.x );
			msg.Write( source.y );
			msg.Write( source.z );
		}

		return msg;
	}

	/// <summary>
	/// A cache of all the MapInstances that gets updated every frame
	/// </summary>
	readonly List<MapInstance> _networkMapInstanceCache = new();
	readonly List<IDeltaSnapshot> _snapshotObjects = new();
	readonly List<IDeltaSnapshot> _cleanSnapshotObjects = new();
	readonly List<Connection> _sendConnectionList = new();
	Connection[] _sendConnections = [];
	readonly List<Connection> _clientTickConnections = new();
	readonly Dictionary<(Connection, WorldVisibility, NumericVector3), (uint[] Words, bool AllVisible)> _networkVisibilityRows = new();
	int _networkVisibilityThread;

	ReadOnlySpan<uint> GetNetworkVisibilityRow( Connection target, WorldVisibility visibility, NumericVector3 origin, ReadOnlySpan<NumericVector3> sources )
	{
		var key = (target, visibility, origin);
		if ( !_networkVisibilityRows.TryGetValue( key, out var row ) )
		{
			var words = ArrayPool<uint>.Shared.Rent( visibility.VisibilityWordCount );
			try
			{
				row = (words, visibility.Gather( sources, origin, words ));
				_networkVisibilityRows.Add( key, row );
			}
			catch
			{
				ArrayPool<uint>.Shared.Return( words );
				throw;
			}
		}

		return row.AllVisible ? default : row.Words;
	}

	/// <summary>
	/// Are these bounds visible to the specified <see cref="Connection"/>?
	/// </summary>
	public bool IsBBoxVisibleToConnection( Connection target, BBox box )
	{
		var sources = MemoryMarshal.Cast<Vector3, NumericVector3>( target.VisibilityOrigins.AsSpan() );
		var useCachedRow = _networkVisibilityThread == Environment.CurrentManagedThreadId;

		// Every map's visibility has to agree; a map without any sees everything
		for ( var i = 0; i < _networkMapInstanceCache.Count; i++ )
		{
			var map = _networkMapInstanceCache[i].GetNetworkMap();
			var visibility = map?.Visibility;
			if ( visibility is null || visibility.IsEmpty )
				continue;

			NumericVector3 origin = map.Origin;
			var visible = useCachedRow
				? visibility.IsBoxVisibleFromRow( GetNetworkVisibilityRow( target, visibility, origin, sources ), box.Mins, box.Maxs, origin )
				: visibility.IsBoxVisible( sources, box.Mins, box.Maxs, origin );
			if ( !visible )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Is a position visible to the specified <see cref="Connection"/>?
	/// </summary>
	public bool IsPointVisibleToConnection( Connection target, Vector3 position )
	{
		var sources = MemoryMarshal.Cast<Vector3, NumericVector3>( target.VisibilityOrigins.AsSpan() );
		var useCachedRow = _networkVisibilityThread == Environment.CurrentManagedThreadId;

		for ( var i = 0; i < _networkMapInstanceCache.Count; i++ )
		{
			var map = _networkMapInstanceCache[i].GetNetworkMap();
			var visibility = map?.Visibility;
			if ( visibility is null || visibility.IsEmpty )
				continue;

			NumericVector3 origin = map.Origin;
			var visible = useCachedRow
				? visibility.IsPointVisibleFromRow( GetNetworkVisibilityRow( target, visibility, origin, sources ), position, origin )
				: visibility.IsPointVisible( sources, position, origin );
			if ( !visible )
				return false;
		}

		return true;
	}
}
