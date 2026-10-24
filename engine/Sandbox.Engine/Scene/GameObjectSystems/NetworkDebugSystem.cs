using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Utility;
using System.Diagnostics;
using NetworkLog = Sandbox.Diagnostics.DevTools.NetworkLog;

namespace Sandbox;

[Expose]
sealed partial class NetworkDebugSystem : GameObjectSystem<NetworkDebugSystem>
{
	[ConVar( "net_debug_culling", ConVarFlags.Protected | ConVarFlags.Cheat )]
	private static bool DebugCulling { get; set; }

	[ConVar( "net_diag_record", ConVarFlags.Protected, Help = "Record network RPC stats for use with net_diag_dump" )]
	private static bool NetworkRecord { get; set; }

	public NetworkDebugSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, Tick, "Tick" );
	}

	internal Dictionary<string, MessageStats> InboundStats;
	internal Dictionary<string, MessageStats> OutboundStats;
	internal Dictionary<Guid, Dictionary<string, MessageStats>> ConnectionStats;

	internal Dictionary<string, MessageStats> SyncVarInboundStats;
	internal Dictionary<string, MessageStats> SyncVarOutboundStats;
	internal Dictionary<Guid, Dictionary<string, MessageStats>> SyncVarConnectionStats;
	internal Dictionary<string, MessageStats> WireInboundStats;
	internal Dictionary<string, MessageStats> WireOutboundStats;
	private readonly Stopwatch _trackingTimer = new();

	internal enum MessageType
	{
		Rpc,
		Refresh,
		Spawn,
		Snapshot,
		SyncVars,
		Culling,
		StringTable,
		UserCommands
	}

	internal class Sample
	{
		public readonly Dictionary<MessageType, int> BytesPerType = new();
	}

	internal const float SampleRate = 1f / 30f; // 30 Hz
	internal const int MaxSamples = 300; // ~10 seconds of history
	internal readonly Queue<Sample> Samples = new();

	private RealTimeUntil _nextSampleTime = 0f;
	private Sample _currentTick = new();

	[ConCmd( "net_dump_objects" )]
	internal static void DumpNetworkObjects()
	{
		foreach ( var o in Game.ActiveScene.networkedObjects )
		{
			Log.Info( o.GameObject );
		}
	}

	internal class MessageStats
	{
		public int TotalCalls { get; private set; }
		public int TotalBytes { get; private set; }
		public int BytesPerMessage { get; private set; }
		public int PeakBytes { get; private set; }

		/// <summary>
		/// Decoded size of what <see cref="TotalBytes"/> counts compressed, for wire stats.
		/// </summary>
		public long DecodedBytes { get; private set; }

		private CircularBuffer<int> History { get; set; } = new( 10 );
		private int _historySum;

		public void Add( int messageSize, int decodedSize = 0 )
		{
			TotalCalls++;
			DecodedBytes += decodedSize;
			TotalBytes += messageSize;
			if ( messageSize > PeakBytes ) PeakBytes = messageSize;

			if ( History.IsFull ) _historySum -= History.Front();
			History.PushBack( messageSize );
			_historySum += messageSize;
			BytesPerMessage = _historySum / History.Size;
		}
	}

	/// <summary>
	/// How long stats have been accumulating since the last reset (or first tracked message).
	/// </summary>
	internal TimeSpan TrackingElapsed => _trackingTimer.Elapsed;

	/// <summary>
	/// Reset all accumulated RPC tracking stats.
	/// </summary>
	internal void Reset()
	{
		InboundStats = null;
		OutboundStats = null;
		ConnectionStats = null;
		SyncVarInboundStats = null;
		SyncVarOutboundStats = null;
		SyncVarConnectionStats = null;
		WireInboundStats = null;
		WireOutboundStats = null;
		_trackingTimer.Reset();
	}

	private void EnsureInitialized()
	{
		if ( _trackingTimer.IsRunning )
			return;

		InboundStats = new();
		OutboundStats = new();
		ConnectionStats = new();
		SyncVarInboundStats = new();
		SyncVarOutboundStats = new();
		SyncVarConnectionStats = new();
		WireInboundStats = new();
		WireOutboundStats = new();
		_trackingTimer.Start();
	}

	/// <summary>
	/// Track a packed lifecycle message or reliable sync table at the same size as the profiler.
	/// RPCs and individual sync vars have their own hooks.
	/// </summary>
	internal static void TrackPackedMessage( string name, int size, bool outbound, Connection peer, Guid targetId = default )
	{
		var category = name switch
		{
			nameof( ObjectCreateMsg ) or nameof( ObjectCreateBatchMsg ) => MessageType.Spawn,
			nameof( ObjectRefreshMsg ) => MessageType.Refresh,
			nameof( InitialSnapshotResponse ) or nameof( LoadSceneSnapshotMsg ) or nameof( HostHandoffMsg ) or nameof( HostResyncMsg ) => MessageType.Snapshot,
			nameof( ObjectNetworkTableMsg ) or nameof( SceneNetworkTableMsg ) => MessageType.SyncVars,
			_ => (MessageType?)null
		};

		if ( !outbound && category is { } type )
			Current?.Record( type, size );

		if ( category is MessageType.Snapshot )
		{
			NetworkLog.Message( NetworkLog.Kind.Snapshot, name, size, outbound, peer, targetId );
		}
		else if ( category is MessageType.Spawn or MessageType.Refresh || name is nameof( ObjectDetachMsg ) or nameof( ObjectDestroyMsg ) )
		{
			NetworkLog.Message( NetworkLog.Kind.Object, name, size, outbound, peer, targetId );
			Current?.CountCall( name, size, outbound, peer );
		}
	}

	/// <summary>
	/// Whether calls are being tracked, so callers can skip building their names.
	/// </summary>
	internal bool TracksCalls => Collects || Diagnostics.Profiler.RecordsNetwork;

	internal static bool Collects => NetworkRecord || Diagnostics.DevTools.IsCollecting( "network" );

	/// <summary>
	/// <see cref="Collects"/> as of this frame, for worker threads.
	/// </summary>
	internal static volatile bool CollectsThisFrame;

	/// <summary>
	/// Track an RPC and its arguments. A null peer is a broadcast.
	/// </summary>
	internal void TrackRpc( string name, int msgSize, bool outbound, Connection peer, object owner, string args )
	{
		Diagnostics.Profiler.RecordNetwork( Diagnostics.Profiler.NetworkKind.Rpc, name, msgSize, outbound );

		if ( !Collects )
			return;

		NetworkLog.Rpc( name, msgSize, outbound, peer, owner, args );
		CountCall( name, msgSize, outbound, peer );
	}

	/// <summary>
	/// Track a broadcast RPC narrowed by <see cref="Rpc.Filter"/>. One that goes to nobody is logged but not counted.
	/// </summary>
	internal void TrackFilteredRpc( string name, int msgSize, IReadOnlyList<Connection> recipients, object owner, string args )
	{
		if ( recipients.Count == 0 )
		{
			NetworkLog.FilteredRpc( name, 0, recipients, owner, args );
			return;
		}

		Diagnostics.Profiler.RecordNetwork( Diagnostics.Profiler.NetworkKind.Rpc, name, msgSize, outbound: true );

		if ( !Collects )
			return;

		NetworkLog.FilteredRpc( name, msgSize, recipients, owner, args );
		CountCall( name, msgSize, outbound: true, null );
	}

	void CountCall( string name, int msgSize, bool outbound, Connection source, bool sync = false )
	{
		EnsureInitialized();
		var stats = sync
			? outbound ? SyncVarOutboundStats : SyncVarInboundStats
			: outbound ? OutboundStats : InboundStats;

		if ( !stats.TryGetValue( name, out var stat ) )
			stat = stats[name] = new();

		stat.Add( msgSize );

		// Per-connection breakdown for inbound messages
		if ( !outbound && source is not null )
		{
			var connections = sync ? SyncVarConnectionStats : ConnectionStats;
			if ( !connections.TryGetValue( source.Id, out var connStats ) )
				connStats = connections[source.Id] = new();

			if ( !connStats.TryGetValue( name, out var connStat ) )
				connStat = connStats[name] = new();

			connStat.Add( msgSize );
		}
	}

	/// <summary>
	/// Track a sync var property update for diagnostic purposes.
	/// </summary>
	internal void TrackSync( Network.NetworkTable.Entry entry, ReadOnlySpan<byte> wire, bool outbound = false, Connection source = default )
	{
		Diagnostics.Profiler.RecordNetwork( Diagnostics.Profiler.NetworkKind.SyncVar, entry.DebugName, wire.Length, outbound );

		if ( !Collects )
			return;

		NetworkLog.SyncVar( entry, wire, outbound, outbound ? null : source );
		CountCall( entry.DebugName, wire.Length, outbound, source, sync: true );
	}

	/// <summary>
	/// Track the compressed size of a message and its <paramref name="decoded"/> size, by type or RPC method, for the
	/// profiler and the overlay. Sent ones once for each connection they go to. Main thread.
	/// </summary>
	internal static void TrackWire( string name, int bytes, bool outbound = false, int decoded = 0 )
	{
		if ( bytes <= 0 )
			return;

		Diagnostics.Profiler.RecordNetwork( Diagnostics.Profiler.NetworkKind.Wire, name, bytes, outbound );

		if ( !Collects || Current is not { } system )
			return;

		system.EnsureInitialized();

		var stats = outbound ? system.WireOutboundStats : system.WireInboundStats;
		if ( !stats.TryGetValue( name, out var stat ) )
			stat = stats[name] = new();

		stat.Add( bytes, decoded );
	}

	/// <summary>
	/// Record the size of a message by category to be added to the current tick sample. These
	/// can be shown on a network graph.
	/// </summary>
	internal void Record( MessageType type, int size )
	{
		if ( !Diagnostics.DevTools.IsCollecting( "network" ) )
			return;

		if ( !_currentTick.BytesPerType.TryAdd( type, size ) )
			_currentTick.BytesPerType[type] += size;
	}

	void Tick()
	{
		CollectsThisFrame = Collects;

		if ( DebugCulling )
		{
			DrawPvs();
		}

		DrawDormancy();

		if ( !_nextSampleTime )
			return;

		Samples.Enqueue( _currentTick );

		// Once the history is full, the oldest sample is reused for the next
		if ( Samples.Count > MaxSamples )
		{
			_currentTick = Samples.Dequeue();
			_currentTick.BytesPerType.Clear();
		}
		else
		{
			_currentTick = new Sample();
		}

		_nextSampleTime = SampleRate;
	}

	void DrawPvs()
	{
		using var _ = Gizmo.PushScope();
		Gizmo.Draw.IgnoreDepth = true;

		foreach ( var no in Scene.networkedObjects )
		{
			using ( Gizmo.PushObjectScope( no, no.GameObject.WorldTransform ) )
			{
				var bounds = no.GameObject.GetLocalBounds();
				var isVisible = Scene.IsPointVisibleToConnection( Connection.Local, no.GameObject.WorldPosition );

				if ( no.IsProxy )
					isVisible = !no.GameObject.IsNetworkCulled;

				Gizmo.Draw.Color = isVisible ? Color.Green : Color.Red;

				if ( isVisible )
				{
					Gizmo.Draw.LineBBox( bounds );
				}
				else
				{
					Gizmo.Draw.Sprite( Vector3.Zero, 32f, "materials/gizmo/tracked_object.png" );
				}
			}
		}
	}
}
