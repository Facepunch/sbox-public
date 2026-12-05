using System.Runtime.CompilerServices;
using Sandbox.Network;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Sandbox;

internal sealed partial class NetworkObject : IValid, IDeltaSnapshot, INetworkWakeable
{
	internal NetworkObject RootNetworkObject => GameObject.RootNetwork.RootGameObject._net;
	internal GameObject GameObject { get; set; }

	Guid IDeltaSnapshot.Id => Id;
	uint IDeltaSnapshot.DirtyRevision => DirtyRevision;

	/// <summary>
	/// The unique <see cref="Guid"/> of the underlying <see cref="GameObject"/>.
	/// </summary>
	internal Guid Id => GameObject.Id;

	/// <summary>
	/// The <see cref="Guid"/> of the connection that created this.
	/// </summary>
	public Guid Creator { get; private set; }

	public bool IsValid => GameObject.IsValid();

	/// <summary>
	/// If true, then this object is spawning on the host, on behalf of another client. While it's
	/// doing this, we're going to act like the host is the owner... so that anything called in
	/// OnAwake will think we're not a proxy - until we've fully handed it off.
	/// </summary>
	bool _isNetworkSpawning;

	/// <summary>
	/// The <see cref="Guid"/> of the connection that owns this.
	/// </summary>
	public Guid Owner
	{
		get;
		set
		{
			if ( field == value )
			{
				UpdateIsOwner();
				UpdateIsProxy();

				return;
			}

			var oldOwner = field;
			field = value;

			UpdateIsOwner();
			UpdateIsProxy();

			OnOwnerChanged( field, oldOwner );
		}
	}

	/// <summary>
	/// Are we the owner of this networked object?
	/// </summary>
	public bool IsOwner { get; private set; }

	/// <summary>
	/// Is this networked object unowned?
	/// </summary>
	public bool IsUnowned { get; private set; } = true;

	/// <summary>
	/// This is a proxy if we don't own this networked object.
	/// </summary>
	public bool IsProxy { get; private set; }

	/// <summary>
	/// Whether this object has been culled for every connection long enough to leave the pending update set.
	/// Its visibility is still checked every tick, which wakes it.
	/// </summary>
	public bool IsDeltaDormant { get; private set; }

	/// <summary>
	/// Whether all current recipients have acknowledged this object's snapshot.
	/// </summary>
	public bool IsFullyUpdated { get; set; }

	private void UpdateIsProxy()
	{
		IsProxy = !(_isNetworkSpawning || IsOwner || (IsUnowned && Networking.IsHost));
		RefreshKeepsAwake();
	}

	private void UpdateIsOwner()
	{
		IsUnowned = Owner == Guid.Empty;
		IsOwner = Owner == Connection.Local.Id;
	}

	/// <summary>
	/// Current snapshot version for this networked object.
	/// </summary>
	public ushort SnapshotVersion => LocalSnapshotState.Version;

	bool _clearInterpolationFlag;
	bool _hasNetworkDestroyed;
	bool _initialized;

	internal void OnHotload()
	{
		// Build the network table again as properties may have changed.
		CreateDataTable();
		MarkDirty();
	}

	internal NetworkMode ModeBeforeSpawn { get; }

	internal NetworkObject( GameObject source, NetworkMode modeBeforeSpawn = NetworkMode.Object )
	{
		GameObject = source;
		ModeBeforeSpawn = modeBeforeSpawn;
	}

	/// <summary>
	/// Initialize and spawn this networked object with the specified owner <see cref="Connection"/>.
	/// </summary>
	internal void InitializeForConnection( Connection owner, bool enable )
	{
		if ( _initialized )
			throw new( "NetworkObject already initialized" );

		using var _ = PerformanceStats.Timings.Network.Scope();

		_initialized = true;

		if ( owner is not null )
		{
			Creator = owner.Id;
			Owner = owner.Id;
		}
		else
		{
			Creator = Guid.Empty;
			Owner = Guid.Empty;
		}

		CreateDataTable();

		// Keep track of us
		GameObject.Scene.RegisterNetworkedObject( this );

		// Call OnAwake on everything. We allow you to enable here because if you're the
		// host spawning this object for other connections, then you probably want to act
		// like the owner of it while OnAwake/OnEnabled is being called.
		_isNetworkSpawning = true;
		UpdateIsProxy();

		GameObject.Enabled = enable;
		CallNetworkSpawn( owner );

		_isNetworkSpawning = false;
		UpdateIsProxy();

		// A spawn hook may have added components or children: their sync properties go in the table too
		RegisterPropertiesRecursive();

		// Tell the world that we're here
		BroadcastNetworkSpawn( owner );
	}

	/// <summary>
	/// Call INetworkSpawn hooks
	/// </summary>
	private void CallNetworkSpawn( Connection owner )
	{
		foreach ( var target in GameObject.Components.GetAll<Component.INetworkSpawn>( FindMode.EverythingInSelfAndDescendants ).ToArray() )
		{
			try
			{
				target.OnNetworkSpawn( owner );
			}
			catch ( Exception e )
			{
				Log.Error( e );
			}
		}
	}

	/// <summary>
	/// Tell everyone that we exist, and spawn any child network objects with the same owner.
	/// </summary>
	void BroadcastNetworkSpawn( Connection owner )
	{
		// Tell everyone that we exist
		SceneNetworkSystem.Instance?.NetworkSpawnBroadcast( this );

		// If we have any child network objects, then spawn them with the same owner
		GameObject.NetworkSpawnRecursive( owner );
	}

	/// <summary>
	/// Initialize this networked object from a create message.
	/// </summary>
	internal void Initialize( ObjectCreateMsg msg )
	{
		if ( _initialized )
			throw new( "NetworkObject already initialized" );

		using var _ = PerformanceStats.Timings.Network.Scope();

		_initialized = true;

		Creator = msg.Creator;
		Owner = msg.Owner;

		CreateDataTable();
		OnCreateMessage( msg );

		GameObject.Scene.RegisterNetworkedObject( this );
	}

	internal void Dispose()
	{
		GameObject.Scene.UnregisterNetworkObject( this );
		GameObject = default;
	}

	internal void ClearInterpolation()
	{
		ClearStep();

		if ( IsProxy ) return;
		_clearInterpolationFlag = true;
		MarkDirty();
	}

	/// <summary>
	/// Only changes to locally authored, synchronized transform channels need a new snapshot.
	/// Interpolated poses and inherited world transforms are not replicated state.
	/// </summary>
	internal void MarkTransformDirty( in Transform previous, in Transform value )
	{
		if ( IsProxy ) return;
		if ( HasSyncedTransformChange( previous, value ) )
			MarkDirty();
	}

	private bool HasSyncedTransformChange( in Transform previous, in Transform value )
	{
		var flags = GameObject.Network.Flags;
		return ((flags & NetworkFlags.NoPositionSync) == 0 && !previous.Position.Equals( value.Position ))
			|| ((flags & NetworkFlags.NoRotationSync) == 0 && !previous.Rotation.Equals( value.Rotation ))
			|| ((flags & NetworkFlags.NoScaleSync) == 0 && !previous.Scale.Equals( value.Scale ));
	}

	/// <summary>
	/// Whether this object is in the scene's pending network update set.
	/// </summary>
	internal bool IsDirty { get; set; }

	internal uint DirtyRevision { get; private set; }

	// Use game time so paused or slowed simulations keep recently changed objects awake.
	private double _dormantAfter;

	private void ExtendDormancyGrace() => _dormantAfter = Time.NowDouble + 1.0;

	/// <summary>
	/// Whether this peer controls entries that must be polled (<see cref="SyncFlags.Query"/>, plain collections).
	/// Cached on property and control changes to avoid scanning the table every send.
	/// </summary>
	internal bool KeepsAwake { get; private set; }

	internal void RefreshKeepsAwake()
	{
		var keepsAwake = dataTable?.HasControlledPollEntries() == true;
		if ( keepsAwake == KeepsAwake ) return;

		KeepsAwake = keepsAwake;

		if ( IsDirty )
			GameObject?.Scene?.MoveNetworkObjectPendingList( this );
	}

	/// <summary>
	/// Whether this object may leave the pending update set at <paramref name="now"/>, read once per send by the caller.
	/// </summary>
	internal bool CanSleepAt( double now ) => !KeepsAwake && now >= _dormantAfter;

	/// <summary>
	/// Wake this object and keep it pending until its current state is acknowledged.
	/// </summary>
	public void MarkDirty()
	{
		// Network containers can outlive the object that owns them.
		if ( !IsValid ) return;
		if ( IsProxy && !Networking.IsHost ) return;

		// Animation sets bone and attachment transforms from worker threads.
		if ( !ThreadSafe.IsMainThread )
		{
			GameObject.Scene.QueueWorkerThreadNetworkWake( this );
			return;
		}

		DirtyRevision = unchecked(DirtyRevision + 1);
		IsFullyUpdated = false;
		ExtendDormancyGrace();
		IsDeltaDormant = false;
		GameObject.Scene.MarkNetworkObjectDirty( this );
	}

	// Fixed update moves us a step at a time, we send where the owner shows us in between like local interpolation does
	Transform _stepFrom;
	double _stepStart;
	double _stepEnd;

	internal void ClearStep() => _stepEnd = 0;

	/// <summary>
	/// <paramref name="stepped"/> is whether the owner interpolates to it, otherwise it snaps there.
	/// </summary>
	internal void OnLocalTransformSet( in Transform from, in Transform to, bool stepped )
	{
		if ( stepped )
		{
			if ( _stepStart != Time.NowDouble )
			{
				_stepFrom = from;
				_stepStart = Time.NowDouble;
				_stepEnd = Time.NowDouble + Time.Delta;
			}

			return;
		}

		if ( from.Position != to.Position ) _stepFrom.Position = to.Position;
		if ( from.Rotation != to.Rotation ) _stepFrom.Rotation = to.Rotation;
		if ( from.Scale != to.Scale ) _stepFrom.Scale = to.Scale;
	}

	/// <summary>
	/// Our local transform at <paramref name="time"/>, between the last fixed update step's start and its target.
	/// </summary>
	internal Transform SampleLocal( double time )
	{
		var target = GameObject.Transform.TargetLocal;
		if ( IsProxy || time >= _stepEnd || GameObject.Flags.Contains( GameObjectFlags.NoInterpolation ) )
			return target;

		var t = (float)Math.Clamp( (time - _stepStart) / (_stepEnd - _stepStart), 0, 1 );
		return new Transform(
			Vector3.Lerp( _stepFrom.Position, target.Position, t ),
			Rotation.Slerp( _stepFrom.Rotation, target.Rotation, t ),
			Vector3.Lerp( _stepFrom.Scale, target.Scale, t ) );
	}

	internal bool CanDropOwnership( Connection source )
	{
		// Conna: accept all requests for now. In future, maybe we can do something with INetworkListener?
		return true;
	}

	internal bool CanAssignOwnership( Connection source, Guid target )
	{
		// Conna: accept all requests for now. In future, maybe we can do something with INetworkListener?
		return true;
	}

	internal bool CanTakeOwnership( Connection source )
	{
		// Conna: accept all requests for now. In future, maybe we can do something with INetworkListener?
		return true;
	}

	internal void OnNetworkDestroy()
	{
		_hasNetworkDestroyed = true;
		GameObject.Destroy();
	}

	/// <summary>
	/// Send a detach message to all other clients. Only the host can detach
	/// a networked object.
	/// </summary>
	internal void SendNetworkDetach()
	{
		if ( SceneNetworkSystem.Instance is null ) return;
		if ( Networking.IsDisconnecting ) return;
		if ( !Networking.IsHost ) return;

		SceneNetworkSystem.Instance.NetworkDetachBroadcast( this );
	}

	internal void SendNetworkDestroy()
	{
		if ( SceneNetworkSystem.Instance is null ) return;
		if ( Networking.IsDisconnecting ) return;
		if ( _hasNetworkDestroyed ) return;
		if ( IsProxy && !Networking.IsHost ) return;

		SceneNetworkSystem.Instance.NetworkDestroyBroadcast( this );
	}

	// Snapshots sent after a refresh can get there before it. A new version has the receiver turn them away, so their
	// values are sent again once it has the refresh.
	LocalSnapshotState WriteRefreshSnapshot()
	{
		// Transforms are sampled at the send time, which is from the last send otherwise
		SceneNetworkSystem.Instance?.DeltaSnapshots.UpdateTime();

		LocalSnapshotState.Version++;
		MarkDirty();
		return WriteSnapshotState();
	}

	private static readonly GameObject.SerializeOptions _refreshSerializeOptions = new() { SingleNetworkObject = true, SkipNulls = true };

	internal ObjectRefreshMsg GetRefreshMessage()
	{
		var system = SceneNetworkSystem.Instance;
		if ( system is null )
			throw new Exception( "SceneNetworkSystem is null" );

		var snapshot = WriteRefreshSnapshot();

		using var blobs = BlobDataSerializer.Capture();
		var jsonData = NetworkJson.Serialize( GameObject, _refreshSerializeOptions );
		if ( jsonData is null )
			throw new( $"Unable to serialize {GameObject.Id} ({GameObject.Name})" );

		var msg = new ObjectRefreshMsg
		{
			Guid = GameObject.Id,
			Parent = GameObject.Parent.Id,
			JsonData = jsonData,
			BlobData = blobs.ToByteArray(),
			TableData = WriteReliableData(),
			Snapshot = system.DeltaSnapshots.GetFullSnapshotData( snapshot )
		};

		return msg;
	}

	private static readonly GameObject.SerializeOptions _refreshDescendantSerializeOptions = new() { SingleNetworkObject = true, IgnoreChildren = true, SkipNulls = true };

	// A prefab instance goes with its children, like the whole instance it used to be sent as
	private static readonly GameObject.SerializeOptions _refreshDescendantInstanceSerializeOptions = new() { SingleNetworkObject = true, SkipNulls = true };

	private static readonly GameObject.SerializeOptions _componentRefreshSerializeOptions = new() { SingleNetworkObject = true, SkipNulls = true };

	internal void SendNetworkRefresh( GameObject go )
	{
		var system = SceneNetworkSystem.Instance;
		if ( system is null ) return;
		if ( go is null ) return;
		if ( !system.HasBroadcastRecipients() )
		{
			MarkDirty();
			return;
		}

		if ( go == GameObject )
		{
			// If the object passed isn't actually a descendant, then refresh
			// the entire tree.
			SendNetworkRefresh();
			return;
		}

		if ( go.IsDestroyed )
		{
			// We want to tell clients that this component has been destroyed...
			var msg = new ObjectDestroyDescendantMsg
			{
				Guid = go.Id
			};

			system.Broadcast( msg );
			return;
		}

		if ( !go.IsAncestor( GameObject ) )
			return;

		{
			using var blobs = BlobDataSerializer.Capture();

			// Not networked
			var json = NetworkJson.Serialize( go, go.IsOutermostPrefabInstanceRoot ? _refreshDescendantInstanceSerializeOptions : _refreshDescendantSerializeOptions );
			if ( json is null )
				return;

			var snapshot = WriteRefreshSnapshot();

			var msg = new ObjectRefreshDescendantMsg
			{
				GameObjectId = GameObject.Id,
				ParentId = go.Parent.Id,
				JsonData = json,
				BlobData = blobs.ToByteArray(),
				TableData = WriteReliableData(),
				Snapshot = system.DeltaSnapshots.GetFullSnapshotData( snapshot )
			};

			system.Broadcast( msg );
		}
	}

	internal void SendNetworkRefresh( Component component )
	{
		var system = SceneNetworkSystem.Instance;
		if ( system is null ) return;

		if ( component is null ) return;
		if ( !system.HasBroadcastRecipients() )
		{
			MarkDirty();
			return;
		}

		// Destroying a component takes it out of the directory straight away, but it stays valid until its callback batch ends.
		if ( !component.IsValid() || component.Scene.Directory.FindComponentByGuid( component.Id ) != component )
		{
			// We want to tell clients that this component has been destroyed...
			var msg = new ObjectDestroyComponentMsg
			{
				Guid = component.Id
			};

			system.Broadcast( msg );
			return;
		}

		{
			using var blobs = BlobDataSerializer.Capture();

			// Not networked
			var json = NetworkJson.Serialize( component, _componentRefreshSerializeOptions );
			if ( json is null )
				return;

			var snapshot = WriteRefreshSnapshot();

			var msg = new ObjectRefreshComponentMsg
			{
				JsonData = json,
				BlobData = blobs.ToByteArray(),
				GameObjectId = component.GameObject.Id,
				TableData = WriteReliableData(),
				Snapshot = system.DeltaSnapshots.GetFullSnapshotData( snapshot )
			};

			system.Broadcast( msg );
		}
	}

	internal void SendNetworkRefresh()
	{
		var system = SceneNetworkSystem.Instance;
		if ( system is null ) return;
		if ( !system.HasBroadcastRecipients() )
		{
			// Registration still happens in Network.Refresh. A later join captures the current hierarchy and table.
			MarkDirty();
			return;
		}

		var msg = GetRefreshMessage();
		system.Broadcast( msg );
	}

	private struct CullState
	{
		public bool Culled;
		public float LastVisibleAt;
	}

	internal readonly LocalSnapshotState LocalSnapshotState = new();

	private readonly HashSet<Guid> _culledConnections = [];
	private readonly HashSet<Guid> _createMessageConnections = [];
	private readonly Dictionary<Guid, CullState> _cullStates = new();
	private readonly SnapshotValueCache _snapshotCache = new();
	private TimeUntil _nextUpdateCachedBounds;
	private BBox _cachedLocalBounds;

	/// <summary>
	/// Only cull this object if we've been invisible for this long.
	/// </summary>
	private const float CullDelay = 2f;

	/// <summary>
	/// How long an object must have been culled for every connection before it leaves the pending update set.
	/// </summary>
	private const float DormancyThreshold = 3f;

	private bool IsCulledForAll( Connection[] targets, float timeNow )
	{
		for ( var i = 0; i < targets.Length; i++ )
		{
			if ( !_cullStates.TryGetValue( targets[i].Id, out var state )
				|| !state.Culled
				|| timeNow - state.LastVisibleAt < DormancyThreshold )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Force the cull-delay grace period to expire for all connections tracking this object, so the
	/// next call to <see cref="IDeltaSnapshot.UpdateTransmitState"/> re-evaluates visibility immediately
	/// instead of waiting out <see cref="CullDelay"/>.
	/// </summary>
	internal void ForceVisibilityUpdate()
	{
		foreach ( var id in _cullStates.Keys )
		{
			var state = _cullStates[id];
			if ( state.Culled )
				continue;

			state.LastVisibleAt = Time.Now - CullDelay;
			_cullStates[id] = state;
		}
	}

	/// <summary>
	/// Remove a connection id from any internal data structures.
	/// </summary>
	/// <param name="id"></param>
	internal void RemoveConnection( Guid id )
	{
		_culledConnections.Remove( id );
		_createMessageConnections.Remove( id );
		_cullStates.Remove( id );
	}

	/// <summary>
	/// Called when the host has changed.
	/// </summary>
	internal void OnHostChanged( Connection previousHost, Connection newHost )
	{
		ClearConnections();
		UpdateIsOwner();
		UpdateIsProxy();
		MarkDirty();
	}

	/// <summary>
	/// Clear all connections associated with the local snapshot state.
	/// </summary>
	private void ClearConnections()
	{
		LocalSnapshotState.ClearConnections();
		_createMessageConnections.Clear();
	}

	bool IDeltaSnapshot.ShouldTransmit( Connection target )
	{
		return GameObject.Network.AlwaysTransmit || !_culledConnections.Contains( target.Id );
	}

	bool IDeltaSnapshot.UpdateTransmitState( Connection[] targets ) => UpdateTransmitState( targets );

	private bool UpdateTransmitState( Connection[] targets )
	{
		if ( GameObject.Network.AlwaysTransmit )
		{
			IsDeltaDormant = false;

			for ( var i = 0; i < targets.Length; i++ )
			{
				var target = targets[i];

				if ( !_culledConnections.Remove( target.Id ) )
					continue;

				EnsureCreateMessageSent( target );
				GameObject.Network.SetCullState( target, false );
			}

			return true;
		}

		if ( targets.Length == 0 )
		{
			IsDeltaDormant = false;
			return false;
		}

		if ( _nextUpdateCachedBounds )
		{
			// Let's update the cached local bounds every half a second.
			_nextUpdateCachedBounds = 0.5f;
			_cachedLocalBounds = GameObject.GetLocalBounds();
		}

		var shouldTransmitToAny = false;
		var worldBounds = _cachedLocalBounds + GameObject.WorldPosition;
		var timeNow = Time.Now;

		var rootNetworkObject = RootNetworkObject;
		IDeltaSnapshot root = rootNetworkObject != this ? rootNetworkObject : null;

		for ( var i = 0; i < targets.Length; i++ )
		{
			var target = targets[i];

			ref var state = ref CollectionsMarshal.GetValueRefOrAddDefault( _cullStates, target.Id, out var exists );

			if ( !exists )
			{
				state = new CullState
				{
					Culled = false,
					LastVisibleAt = timeNow
				};
			}

			if ( !state.Culled )
				shouldTransmitToAny = true;

			if ( (root?.ShouldTransmit( target ) ?? false) || IsVisible( target, worldBounds ) )
			{
				state.LastVisibleAt = timeNow;

				// Ensure a create before transmitting; objects omitted from a join snapshot start culled.
				EnsureCreateMessageSent( target );

				if ( !state.Culled )
					continue;

				if ( !_culledConnections.Remove( target.Id ) )
					continue;

				SceneNetworkSystem.Instance?.DeltaSnapshots.ForgetObject( LocalSnapshotState, target );
				GameObject.Network.SetCullState( target, false );
				MarkDirty();

				shouldTransmitToAny = true;
				state.Culled = false;
			}
			else
			{
				var timeSinceVisible = timeNow - state.LastVisibleAt;

				if ( state.Culled || timeSinceVisible < CullDelay )
					continue;

				if ( !_culledConnections.Add( target.Id ) )
					continue;

				GameObject.Network.SetCullState( target, true );
				state.Culled = true;
			}
		}

		IsDeltaDormant = !shouldTransmitToAny && IsCulledForAll( targets, timeNow ) && CanSleepAt( Time.NowDouble );

		return shouldTransmitToAny;
	}

	internal bool CanProbeVisibility => (!IsProxy || Networking.IsHost) && !GameObject.Network.AlwaysTransmit;

	internal bool ProbeVisibility( Connection[] targets )
	{
		var revision = DirtyRevision;
		UpdateTransmitState( targets );
		return DirtyRevision != revision;
	}

	/// <summary>
	/// Ensure that a create message has been sent to the specified <see cref="Connection"/>. If it has not, then send it.
	/// </summary>
	/// <param name="target"></param>
	internal void EnsureCreateMessageSent( Connection target )
	{
		if ( !CanSerializeCreate() )
			return;

		if ( !Networking.IsHost )
			return;

		if ( !_createMessageConnections.Add( target.Id ) )
			return;

		target.SendMessage( GetCreateMessage() );
		MarkDirty();
	}

	/// <summary>
	/// Should this object be included in an initial snapshot for the given connection? True if it's
	/// always transmitted, snapshot-only, or currently visible to the connection.
	/// </summary>
	internal bool ShouldIncludeInSnapshot( Connection source )
	{
		var go = GameObject;
		if ( !go.IsValid() )
			return false;

		return go.Network.AlwaysTransmit || go.NetworkMode == NetworkMode.Snapshot
			|| IsVisible( source, go.GetLocalBounds() + go.WorldPosition );
	}

	internal bool HasSentCreate( Connection target ) => _createMessageConnections.Contains( target.Id );

	/// <summary>
	/// Left out of <paramref name="target"/>'s snapshot: culled for them, so its create goes once they can see it.
	/// </summary>
	internal void CullUntilVisible( Connection target )
	{
		if ( GameObject.Network.AlwaysTransmit )
			return;

		_culledConnections.Add( target.Id );
		_cullStates[target.Id] = new CullState { Culled = true, LastVisibleAt = float.NegativeInfinity };
	}

	/// <summary>
	/// Mark that a create message has been sent to the specified <see cref="Connection"/>.
	/// </summary>
	/// <param name="target"></param>
	internal void MarkCreateMessageSent( Connection target )
	{
		_createMessageConnections.Add( target.Id );
	}

	/// <summary>
	/// Is this network object visible to the provided <see cref="Connection"/>. We'll check if we
	/// have a culler component and use that, but we'll also use our bounds to determine if we're
	/// visible.
	/// </summary>
	internal bool IsVisible( Connection target, BBox worldBounds )
	{
		// Do we have a INetworkVisible? We're going to let that take priority.
		var go = GameObject;
		if ( go.Enabled && go.NetworkVisibility is not null )
		{
			return go.NetworkVisibility.IsVisibleToConnection( target, worldBounds );
		}

		// Global culling
		return go.Scene.IsBBoxVisibleToConnection( target, worldBounds );
	}

	private const int SnapshotPositionSlot = 1;
	private const int SnapshotRotationSlot = 2;
	private const int SnapshotScaleSlot = 3;
	private const int SnapshotInterpolationSlot = 4;
	private const int SnapshotEnabledSlot = 5;

	LocalSnapshotState IDeltaSnapshot.WriteSnapshotState() => WriteSnapshotState();

	/// <summary>
	/// How far a step of our local position goes in the world. A scaled up parent scales up the error.
	/// </summary>
	float PositionScale()
	{
		if ( GameObject.Parent is not { } parent || parent is Scene )
			return 1;

		var scale = parent.WorldScale;
		return MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
	}

	private LocalSnapshotState WriteSnapshotState()
	{
		var system = SceneNetworkSystem.Instance;
		if ( system is null ) return null;

		var flags = GameObject.Network.Flags;

		LocalSnapshotState.Begin();
		LocalSnapshotState.SnapshotId = system.DeltaSnapshots.CreateSnapshotId( Id );
		LocalSnapshotState.ParentId = GameObject.Parent is null or Scene ? Guid.Empty : GameObject.Parent.Id;
		LocalSnapshotState.ObjectId = Id;
		LocalSnapshotState.Flags = flags;

		if ( !IsProxy )
		{
			var tx = SampleLocal( system.DeltaSnapshots.SendTime );

			Span<byte> encoded = stackalloc byte[Math.Max( SnapshotWire.MaxPositionSize, SnapshotWire.MaxRotationSize )];

			if ( (flags & NetworkFlags.NoPositionSync) == 0 )
				LocalSnapshotState.AddEncoded( _snapshotCache, SnapshotPositionSlot, encoded[..SnapshotWire.WritePosition( encoded, tx.Position, PositionScale() )], LocalSnapshotState.HashFlags.All );
			else
				LocalSnapshotState.Remove( SnapshotPositionSlot );

			if ( (flags & NetworkFlags.NoRotationSync) == 0 )
				LocalSnapshotState.AddEncoded( _snapshotCache, SnapshotRotationSlot, encoded[..SnapshotWire.WriteRotation( encoded, tx.Rotation )], LocalSnapshotState.HashFlags.All );
			else
				LocalSnapshotState.Remove( SnapshotRotationSlot );

			if ( (flags & NetworkFlags.NoScaleSync) == 0 )
				LocalSnapshotState.AddCached( _snapshotCache, SnapshotScaleSlot, tx.Scale, LocalSnapshotState.HashFlags.All );
			else
				LocalSnapshotState.Remove( SnapshotScaleSlot );

			LocalSnapshotState.AddCached( _snapshotCache, SnapshotInterpolationSlot, _clearInterpolationFlag );
			LocalSnapshotState.AddCached( _snapshotCache, SnapshotEnabledSlot, GameObject.Enabled );
		}

		if ( dataTable.QueryValues() )
			ExtendDormancyGrace();
		dataTable.WriteSnapshotState( LocalSnapshotState );

		_clearInterpolationFlag = false;

		return LocalSnapshotState;
	}

	void IDeltaSnapshot.SendNetworkUpdate( bool queryValues )
	{
		if ( queryValues && dataTable.QueryValues( true ) )
			ExtendDormancyGrace();

		if ( !dataTable.HasReliableChanges() )
			return;

		var msg = new ObjectNetworkTableMsg { Guid = GameObject.Id };
		var data = ByteStream.Create( 4096 );

		dataTable.WriteReliableChanged( ref data );
		msg.TableData = data.ToArray();

		data.Dispose();

		SceneNetworkSystem.Instance.Broadcast( msg );
	}

	internal void TransmitStateChanged()
	{
		LocalSnapshotState.ClearConnections();
		MarkDirty();
	}

	private static readonly GameObject.SerializeOptions _createSerializeOptions = new() { SingleNetworkObject = true, SkipNulls = true };
	private static readonly GameObject.SerializeOptions _handoffSerializeOptions = new() { SingleNetworkObject = true, SkipNulls = true, IncludeLocalObjects = true };

	internal bool CanSerializeCreate( bool includeLocalObjects = false )
	{
		if ( GameObject is not { IsDestroyed: false } gameObject || gameObject._net != this )
			return false;

		// A client cannot place a child relative to a parent that stays local.
		var options = includeLocalObjects ? _handoffSerializeOptions : _createSerializeOptions;
		return !gameObject.HasFlagOrParent( GameObjectFlags.NotNetworked ) && options.ShouldSave( gameObject );
	}

	internal bool PreparePendingCreate()
	{
		if ( GameObject is not { IsDestroyed: false } gameObject || gameObject._net != this )
			return false;

		if ( CanSerializeCreate() )
			return true;

		gameObject.CancelPendingNetworkSpawn( this );
		return false;
	}

	internal ObjectCreateMsg GetCreateMessage( bool includeLocalObjects = false, SnapshotCapture capture = null )
	{
		if ( GameObject.Parent is null )
		{
			throw new( $"GameObject {GameObject.Id} ({GameObject.Name} has invalid parent" );
		}

		using var blobs = BlobDataSerializer.Capture();
		var jsonData = NetworkJson.Serialize( GameObject, includeLocalObjects ? _handoffSerializeOptions : _createSerializeOptions );
		if ( jsonData is null )
		{
			throw new( $"Unable to serialize {GameObject.Id} ({GameObject.Name})" );
		}

		capture?.AddObject( jsonData, blobs );
		var create = new ObjectCreateMsg
		{
			Guid = GameObject.Id,
			SnapshotVersion = GameObject._net.LocalSnapshotState.Version,
			Transform = includeLocalObjects ? GameObject.Transform.TargetLocal : SampleLocal( Time.NowDouble ),
			JsonData = capture is null ? jsonData : null,
			BlobData = capture is null ? blobs.ToByteArray() : null,
			Creator = Creator,
			Parent = GameObject.Parent.Id,
			Owner = Owner,
			TableData = WriteDataTable( true ),
			Enabled = GameObject.Enabled
		};

		return create;
	}

	/// <summary>
	/// Re-apply the sync table after lifecycle callbacks, which may have overwritten it.
	/// </summary>
	internal void ReapplyCreateTable( ObjectCreateMsg msg )
	{
		if ( GameObject.IsValid() )
			ReadDataTable( msg.TableData );
	}

	/// <summary>
	/// From a snapshot of an object whose owner sends us its state itself, take what only the host controls.
	/// </summary>
	internal void ReadHostControlled( ObjectCreateMsg msg )
	{
		ReadDataTable( msg.TableData, static ( _, entry ) => entry.FromHost );
	}

	/// <summary>
	/// Its owner left and we cleared it. We could have had a change from them the host never got, so what the host
	/// says about its ownership next goes, even at a version older than ours.
	/// </summary>
	internal bool FollowsHostVersion;

	internal void DoOrphanedAction()
	{
		var action = GameObject.Network.NetworkOrphaned;

		if ( !Networking.IsHost )
			FollowsHostVersion = true;

		if ( action == NetworkOrphaned.Destroy )
		{
			// The host destroys it for everyone. Our idea of the owner can be behind theirs, if the leaver let go just
			// before, and an object destroyed here would be gone for good.
			if ( Networking.IsHost )
				GameObject.Destroy();
			else
				Owner = Guid.Empty;
		}
		else if ( action == NetworkOrphaned.ClearOwner )
		{
			if ( Networking.IsHost )
				GameObject.Network.AssignOwnership( Guid.Empty );
			else
				Owner = Guid.Empty;
		}
		else if ( action == NetworkOrphaned.Random )
		{
			// Only the host can assign ownership to a random connection. Because they'll need to broadcast
			// the random selection to everyone else.
			if ( Networking.IsHost )
			{
				var connections = Connection.All.ToArray();
				var randomIndex = Game.Random.Int( 0, connections.Length - 1 );
				var connection = connections[randomIndex];
				GameObject.Network.AssignOwnership( connection );
			}
			else
			{
				// We're not the host, so let's just clear the owner until we get the new randomly
				// selected owner from the host.
				Owner = Guid.Empty;
			}
		}
		else if ( action == NetworkOrphaned.Host )
		{
			if ( Networking.IsHost )
				GameObject.Network.AssignOwnership( Connection.Host?.Id ?? Guid.Empty );
			else
				Owner = Guid.Empty;
		}
	}

	internal void OnNetworkTableMessage( ObjectNetworkTableMsg message, Connection source = null )
	{
		ReadDataTable( message.TableData, source: source );
	}

	internal void OnRefreshMessage( Connection source, ObjectRefreshMsg message )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		var oldTransform = GameObject.Transform.TargetLocal;
		using ( BlobDataSerializer.LoadFromMemory( message.BlobData ) )
		{
			var jsonObj = JsonNode.Parse( message.JsonData ).AsObject();

			// Only the host can modify network flags after the object has been spawned.
			if ( !source.IsHost )
			{
				jsonObj.Remove( GameObject.JsonKeys.NetworkFlags );
				GameObject.PreserveFromHostSyncMembers( jsonObj );
			}

			GameObject.SetParentFromNetwork( scene.Directory.FindByGuid( message.Parent ) );
			GameObject.NetworkRefresh( jsonObj );
		}

		UpdateFromRefresh( source, message.TableData, message.Snapshot );

		// This is making sure that components of a transform that shouldn't
		// be synchronized are not updated from this message.
		var newTransform = GameObject.Transform.TargetLocal;
		var copyTransform = newTransform;
		var flags = GameObject.Network.Flags;

		if ( (flags & NetworkFlags.NoPositionSync) != 0 )
			copyTransform.Position = oldTransform.Position;

		if ( (flags & NetworkFlags.NoRotationSync) != 0 )
			copyTransform.Rotation = oldTransform.Rotation;

		if ( (flags & NetworkFlags.NoScaleSync) != 0 )
			copyTransform.Scale = oldTransform.Scale;

		if ( copyTransform != newTransform )
			GameObject.Transform.Local = copyTransform;
	}

	internal void UpdateFromRefresh( Connection source, byte[] tableData, byte[] snapshotData )
	{
		RegisterPropertiesRecursive();

		var system = SceneNetworkSystem.Instance;
		if ( system is null ) return;

		ReadDataTable( tableData, source: source );
		// Owner and host can refresh at once, an older refresh must not roll the version back
		var version = DeltaSnapshotSystem.ReadVersion( snapshotData );
		if ( (short)(version - LocalSnapshotState.Version) > 0 )
			LocalSnapshotState.Version = version;

		var bs = ByteStream.CreateReader( snapshotData );
		system.DeltaSnapshots.OnDeltaSnapshot( source, bs );
		bs.Dispose();
	}

	internal void OnCreateMessage( ObjectCreateMsg msg )
	{
		LocalSnapshotState.Version = msg.SnapshotVersion;

		var parent = GameObject.Scene.Directory.FindByGuid( msg.Parent );
		var oldParent = GameObject.Parent;
		var moved = GameObject.Transform.SetLocalTransformFast( msg.Transform );
		GameObject.SetParentFromNetwork( parent );

		// Reparenting already notified
		if ( moved && GameObject.Parent == oldParent )
			GameObject.Transform.TransformChanged();

		GameObject.Enabled = msg.Enabled;
		ReadDataTable( msg.TableData );
	}

	bool IDeltaSnapshot.OnSnapshot( Connection source, DeltaSnapshot snapshot )
	{
		// Don't process this if the source connection does not have control, and they
		// are not the host.
		if ( !HasControl( source ) && !source.IsHost )
			return false;

		// Conna: only what we regard as the owner can modify this shit.
		if ( HasControl( source ) )
		{
			snapshot.TryGetValue<bool>( SnapshotInterpolationSlot, out var clearInterpolation );

			var didTransformChange = false;
			var transform = GameObject.Transform.TargetLocal;

			if ( snapshot.TryGetBytes( SnapshotPositionSlot, out var position ) )
			{
				didTransformChange = true;
				transform.Position = SnapshotWire.ReadPosition( position );
			}

			if ( snapshot.TryGetBytes( SnapshotRotationSlot, out var rotation ) )
			{
				didTransformChange = true;
				transform.Rotation = SnapshotWire.ReadRotation( rotation );
			}

			if ( snapshot.TryGetValue<Vector3>( SnapshotScaleSlot, out var scale ) )
			{
				didTransformChange = true;
				transform.Scale = scale;
			}

			if ( didTransformChange )
			{
				GameObject.Transform.FromNetwork( transform, clearInterpolation, snapshot.Time );
			}
			else if ( clearInterpolation )
			{
				GameObject.Transform.ClearLocalInterpolation();
			}

			if ( snapshot.TryGetValue<bool>( SnapshotEnabledSlot, out var enabled ) )
			{
				GameObject.Enabled = enabled;
			}
		}

		dataTable.ReadSnapshot( source, snapshot );

		return true;
	}

	/// <summary>
	/// Whether the specified <see cref="Connection"/> has control over this networked object. A connection
	/// has control if the object is unowned, and they are the host, or if they own it directly.
	/// </summary>
	internal bool HasControl( Connection c )
	{
		if ( IsUnowned )
			return c.IsHost;

		if ( c == Connection.Local )
			return IsOwner;

		return c.Id == Owner;
	}

	void OnOwnerChanged( Guid newOwner, Guid prevOwner )
	{
		var wasOwner = (prevOwner == Connection.Local.Id) || (prevOwner == Guid.Empty && Networking.IsHost);
		var isOwner = (newOwner == Connection.Local.Id) || (newOwner == Guid.Empty && Networking.IsHost);

		var newConnection = Connection.Find( newOwner );
		var oldConnection = Connection.Find( prevOwner );

		// Conna: clear interpolation when ownership changes.
		GameObject.Transform.ClearLocalInterpolation();

		IGameObjectNetworkEvents.PostToGameObject( GameObject, x => x.NetworkOwnerChanged( newConnection, oldConnection ) );

		if ( wasOwner && !isOwner )
		{
			IGameObjectNetworkEvents.PostToGameObject( GameObject, x => x.StopControl() );
		}

		if ( isOwner && !wasOwner )
		{
			IGameObjectNetworkEvents.PostToGameObject( GameObject, x => x.StartControl() );
		}

		var system = SceneNetworkSystem.Instance;
		system?.DeltaSnapshots.ClearNetworkObject( this );

		LocalSnapshotState.ClearConnections();
		MarkDirty();

		if ( !isOwner )
			return;

		GameObject.IsNetworkCulled = false;
		GameObject.UpdateNetworkCulledState();
	}
}
