using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;

namespace NetSim;

/// <summary>
/// Controls frame scheduling, randomization and the network between simulated peers.
/// </summary>
internal record NetSimSettings
{
	public int Seed { get; init; } = 1;

	/// <summary>
	/// Host frames per second. Clients share the host's frames by default.
	/// </summary>
	public float FrameRate { get; init; } = 60;

	/// <summary>
	/// Set this to run clients on their own frame schedule, with independent frame jitter.
	/// </summary>
	public float? ClientFrameRate { get; init; }

	/// <summary>
	/// How much each frame's length varies around the average, as a fraction of it, like a real frame rate.
	/// </summary>
	public float FrameTimeJitter { get; init; }

	public SimLinkSettings Link { get; init; } = new();

	/// <summary>
	/// Clients also connect to each other directly, like a Steam lobby. Otherwise everything goes through the
	/// host, like a dedicated server.
	/// </summary>
	public bool Mesh { get; init; }
}

/// <summary>
/// A host and any number of clients, each a full game network stack with its own scene, talking through a
/// simulated transport on a simulated clock. Clients join through the real handshake.
/// </summary>
internal sealed class NetSimulation : IDisposable
{
	public NetSimSettings Settings { get; }
	public SimTransport Transport { get; }
	public SimPeer Host { get; }
	public List<SimPeer> Clients { get; } = new();
	public SimGameInstance GameInstance { get; }
	public double Now { get; private set; } = 1000;

	/// <summary>
	/// Duration of the host frame, in seconds.
	/// </summary>
	public float FrameTime { get; private set; }

	/// <summary>
	/// Number of host frames stepped.
	/// </summary>
	public int Frame { get; private set; }

	internal static NetSimulation Current { get; private set; }

	public IEnumerable<SimPeer> Peers => Clients.Prepend( Host );

	// Ids end up in the traffic and change how it compresses, so they come from the seed like everything else
	readonly Random _ids;
	readonly Random _frames;
	double _nextClientFrame;

	public Guid NewId()
	{
		Span<byte> bytes = stackalloc byte[16];
		_ids.NextBytes( bytes );
		return new Guid( bytes );
	}

	readonly IGameInstanceDll _previousGame;
	readonly TypeLibrary _typeLibrary;

	/// <summary>
	/// Start a host on a simulated clock. Clients join through <see cref="Join"/>.
	/// </summary>
	public NetSimulation( NetSimSettings settings = null )
	{
		Settings = settings ?? new NetSimSettings();

		if ( !float.IsFinite( Settings.FrameRate ) || Settings.FrameRate <= 0 )
			throw new ArgumentOutOfRangeException( nameof( settings ), "Host frame rate must be positive and finite." );

		if ( Settings.ClientFrameRate is float rate && (!float.IsFinite( rate ) || rate <= 0) )
			throw new ArgumentOutOfRangeException( nameof( settings ), "Client frame rate must be positive and finite." );

		if ( Settings.FrameTimeJitter is not (>= 0 and < 1) )
			throw new ArgumentOutOfRangeException( nameof( settings ), "Frame jitter must be in [0, 1)." );

		Transport = new SimTransport( this, Settings.Seed ) { Settings = Settings.Link };
		_ids = new Random( Settings.Seed );
		_frames = new Random( Settings.Seed );
		FrameTime = 1f / Settings.FrameRate;

		if ( Settings.ClientFrameRate is float clientRate )
			_nextClientFrame = Now + FrameDuration( clientRate );

		RealTime.SimulatedNow = Now;
		Current = this;

		_typeLibrary = Sandbox.Internal.GlobalGameNamespace.TypeLibrary;
		_previousGame = IGameInstanceDll.Current;
		GameInstance = new SimGameInstance( _typeLibrary );
		IGameInstanceDll.Current = GameInstance;

		Host = CreatePeer( "host", true );

		using ( Host.Enter() )
		{
			Host.System.AddSocket( Host.Socket );
			Host.System.InitializeHost();
		}
	}

	SimPeer CreatePeer( string name, bool isHost )
	{
		var peer = new SimPeer( name, isHost, NewId() ) { LastFrameTime = Now };
		peer.Scene = new Scene();

		using ( peer.Enter() )
		{
			peer.System = new NetworkSystem( name, _typeLibrary )
			{
				// Queue the read itself. Waiting for a worker's completion races its continuation posting.
				SnapshotReaders = new TaskFactory( TaskScheduler.FromCurrentSynchronizationContext() )
			};
			Networking.System = peer.System;

			peer.SceneSystem = new SceneNetworkSystem( _typeLibrary, peer.System );
			peer.System.GameSystem = peer.SceneSystem;

			if ( !isHost && Settings.Mesh )
				peer.System.AddSocket( peer.Socket );
		}

		return peer;
	}

	/// <summary>
	/// Start a client joining. It goes through the handshake over the following frames.
	/// </summary>
	public SimPeer AddClient()
	{
		var peer = CreatePeer( $"client{Clients.Count + 1}", false );

		var hostSide = new SimConnection( Transport, Host, peer );
		var clientSide = new SimConnection( Transport, peer, Host );
		hostSide.Remote = clientSide;
		clientSide.Remote = hostSide;
		peer.ToHost = clientSide;

		using ( peer.Enter() )
		{
			peer.System.Connect( clientSide );
		}

		using ( Host.Enter() )
		{
			Host.Socket.Accept( hostSide );
		}

		Clients.Add( peer );
		return peer;
	}

	/// <summary>
	/// Add a client and run frames until its handshake is done.
	/// </summary>
	public SimPeer Join( int maxFrames = 600 )
	{
		var peer = AddClient();

		for ( var i = 0; i < maxFrames && !peer.IsConnected; i++ )
			Step();

		peer.JoinedFrame = Frame;

		if ( !peer.IsConnected )
			throw new Exception( $"{peer} didn't finish joining: {peer.Local.State}. {string.Join( "; ", GameInstance.Disconnects )}" );

		if ( Settings.Mesh )
		{
			foreach ( var other in Clients )
			{
				if ( other != peer && other.IsConnected )
					LinkPeers( peer, other );
			}
		}

		return peer;
	}

	/// <summary>
	/// Connect two clients directly, each knowing the other by the id the host gave it.
	/// </summary>
	internal void LinkPeers( SimPeer a, SimPeer b )
	{
		var aToB = new SimConnection( Transport, a, b, b.Local.Id );
		var bToA = new SimConnection( Transport, b, a, a.Local.Id );
		aToB.Remote = bToA;
		bToA.Remote = aToB;

		As( a, () => a.Socket.Accept( aToB ) );
		As( b, () => b.Socket.Accept( bToA ) );
	}

	/// <summary>
	/// Advance one host frame, running all client frames due in that interval.
	/// Peers at the same time receive packets together, then the host runs first.
	/// </summary>
	public void Step()
	{
		Frame++;
		var delta = FrameDuration( Settings.FrameRate );
		FrameTime = (float)delta;
		var end = Now + delta;

		if ( Settings.ClientFrameRate is null )
			_nextClientFrame = end;

		// Allow for rounding when the two schedules land on the same frame.
		const double tolerance = 1e-9;
		while ( _nextClientFrame < end - tolerance )
		{
			AdvanceTo( _nextClientFrame );
			RunClients();
		}

		AdvanceTo( end );
		RunFrame( Host );

		if ( _nextClientFrame <= end + tolerance )
			RunClients();
	}

	double FrameDuration( float rate ) => (1 + Settings.FrameTimeJitter * (_frames.NextDouble() * 2 - 1)) / rate;

	void AdvanceTo( double time )
	{
		Now = time;
		RealTime.SimulatedNow = Now;

		Transport.DeliverDue();
	}

	void RunClients()
	{
		foreach ( var client in Clients )
			RunFrame( client );

		if ( Settings.ClientFrameRate is float rate )
			_nextClientFrame = Now + FrameDuration( rate );
	}

	public void Run( int frames, Action<int> beforeFrame = null )
	{
		for ( var i = 0; i < frames; i++ )
		{
			beforeFrame?.Invoke( i );
			Step();
		}
	}

	public void RunSeconds( float seconds ) => Run( (int)MathF.Ceiling( seconds * Settings.FrameRate ) );

	/// <summary>
	/// What the engine does for a game instance each frame, minus Steam.
	/// </summary>
	void RunFrame( SimPeer peer )
	{
		if ( peer.Paused ) return;

		using var scope = peer.Enter();

		RealTime.Delta = RealTime.FrameDelta( Now - peer.LastFrameTime );
		peer.LastFrameTime = Now;

		peer.Sent.SentThisFrame.Clear();
		var transportBefore = Transport.TransportTicks;
		var allocBefore = GC.GetAllocatedBytesForCurrentThread();
		var t0 = System.Diagnostics.Stopwatch.GetTimestamp();

		// EngineLoop starts each frame like this, and runs tasks (a snapshot waiting behind its loading screen) before the game ticks
		Application.FrameCount++;
		FrameStartWaiters.Complete();
		peer.Sync.Drain();

		// GameInstanceDll.Tick advances the scene clock before timestamping incoming snapshots.
		// A client changing scene has none until its snapshot comes in
		var scene = Game.ActiveScene;
		if ( scene is not null )
		{
			scene.UpdateTime( RealTime.Delta );
			scene.SyncServerTime();
			Time.Update( scene.TimeNow, scene.TimeDelta );
		}

		var system = peer.System;
		WaitForSnapshotEncoding( system );
		system.Tick();
		system.SendTableUpdates();
		system.SendHeartbeat();
		system.SendHostStats();

		// Joining can replace the scene during the network tick.
		if ( scene.IsValid() )
			scene.GameTick( 0 );

		system.SendTableUpdates();

		peer.FrameTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0 - (Transport.TransportTicks - transportBefore);
		peer.FrameAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
	}

	static readonly System.Reflection.FieldInfo PendingSends = typeof( Connection ).GetField( "pendingSends", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );

	// Snapshots encode on worker threads; finishing them here makes the frame they go out in the same every run
	static void WaitForSnapshotEncoding( NetworkSystem system )
	{
		foreach ( var connection in system.Connections )
		{
			if ( !connection.HasPendingSends ) continue;

			foreach ( var pending in (System.Collections.IEnumerable)PendingSends.GetValue( connection ) )
			{
				var task = (Task)pending.GetType().GetField( "Item1" ).GetValue( pending );

				// Not work on another thread but a wait for a message, like a direct route's acknowledgement
				if ( task.Status == TaskStatus.WaitingForActivation )
					break;

				((IAsyncResult)task).AsyncWaitHandle.WaitOne();
			}
		}
	}

	/// <summary>
	/// Run something as a peer, between frames.
	/// </summary>
	public T As<T>( SimPeer peer, Func<T> action )
	{
		using var scope = peer.Enter();
		return action();
	}

	public void As( SimPeer peer, Action action )
	{
		using var scope = peer.Enter();
		action();
	}

	public void ResetCounters()
	{
		foreach ( var peer in Peers )
		{
			peer.FrameTicks = 0;
			peer.FrameAllocatedBytes = 0;
			peer.Sent.Clear();
		}
	}

	public void Dispose()
	{
		foreach ( var peer in Peers.Reverse() )
		{
			using ( peer.Enter() )
			{
				peer.Scene?.Destroy();
			}
		}

		IGameInstanceDll.Current = _previousGame;
		if ( Current == this ) Current = null;
		RealTime.SimulatedNow = null;
	}
}
