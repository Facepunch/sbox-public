namespace NetSim;

/// <summary>
/// How far behind other peers see something moving, and that it keeps moving smoothly.
/// </summary>
[TestClass]
public class InterpolationTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void HostKeepsLastValidProxyPose( bool headless )
	{
		using var sim = new NetSimulation( new NetSimSettings() );
		sim.Host.Headless = headless;
		var owner = sim.Join();
		var id = sim.As( owner, () =>
		{
			var go = new GameObject( true, "mover" );
			go.NetworkSpawn();
			return go.Id;
		} );
		sim.RunSeconds( 1 );

		sim.As( sim.Host, () =>
		{
			var go = Game.ActiveScene.Directory.FindByGuid( id );
			Assert.IsTrue( go.IsProxy );
			var pose = new Transform( new Vector3( 20, 10, 0 ) );
			var now = Time.NowDouble;
			go.Transform.FromNetwork( pose, false, now );
			Assert.AreEqual( !headless, go.Transform.Interpolate );

			var invalid = pose.WithScale( float.PositiveInfinity );
			go.Transform.FromNetwork( invalid, false, now );
			Assert.AreEqual( pose, go.Transform.TargetLocal );
			go.Transform.FromNetwork( invalid, true, now );
			Assert.AreEqual( !headless, go.Transform.Interpolate );
			go.Transform.ClearLocalInterpolation();
			Assert.AreEqual( pose, go.LocalTransform );
		} );
	}

	const float Speed = 100;

	/// <summary>
	/// A value that travels alongside the transform on the same snapshot timeline.
	/// </summary>
	public sealed class MotionSample : Component
	{
		/// <summary>
		/// Distance travelled by the owner in simulation time.
		/// </summary>
		[Sync( SyncFlags.Interpolate )]
		public float Distance { get; set; }
	}

	/// <summary>
	/// Directly connected clients keep exchanging snapshots while the host is stalled.
	/// The next heartbeat pulls both clocks back, leaving buffered poses in the future.
	/// </summary>
	[TestMethod]
	public void HostHitchDoesNotFreezePeerInterpolation()
	{
		using var sim = new NetSimulation( new NetSimSettings { Mesh = true } );
		var owner = sim.Join();
		var viewer = sim.Join();
		var mover = sim.As( owner, () =>
		{
			var go = new GameObject( true, "mover" );
			var sample = go.Components.Create<MotionSample>();
			go.NetworkSpawn();
			return sample;
		} );

		var start = sim.Now;
		float Distance() => (float)((sim.Now - start) * Speed);
		void Move()
		{
			mover.Distance = Distance();
			mover.WorldPosition = Vector3.Forward * mover.Distance;
		}

		using var hook = owner.Scene.AddHook( GameObjectSystem.Stage.StartUpdate, 0, Move, nameof( InterpolationTests ), nameof( Move ) );
		sim.RunSeconds( 3 );
		sim.Host.Paused = true;
		sim.RunSeconds( 5 );
		sim.Host.Paused = false;

		var before = viewer.Scene.TimeNow;
		sim.RunSeconds( 0.25f );
		Assert.IsTrue( viewer.Scene.TimeNow < before - 2, "Expected the host heartbeat to rewind the viewer's clock" );

		sim.As( viewer, () =>
		{
			var sample = viewer.Scene.Directory.FindByGuid( mover.GameObject.Id ).Components.Get<MotionSample>();
			// Allow the link and the full adaptive interpolation window.
			var tolerance = Speed * (sim.Transport.Settings.LatencySeconds + 0.1f + (float)Frame);
			Assert.AreEqual( Distance(), sample.WorldPosition.x, tolerance, "Transform stayed on the old clock" );
			Assert.AreEqual( Distance(), sample.Distance, tolerance, "Sync property stayed on the old clock" );
		} );
	}

	internal record struct Seen( double DelaySeconds, double Stalls, double SpeedSpread );

	/// <summary>
	/// The owner moves an object at a constant speed. Returns how far behind the viewer sees it on average, in seconds,
	/// the share of frames it didn't move there, and how much its speed varies between two frames that both moved.
	/// With <paramref name="movesPerSecond"/> the owner moves it that often instead of every frame.
	/// </summary>
	internal static Seen Measure( NetSimulation sim, SimPeer owner, SimPeer viewer, float seconds = 10, float movesPerSecond = 0 )
	{
		var id = sim.As( owner, () =>
		{
			var go = new GameObject( true, "mover" );
			go.NetworkSpawn();
			return go.Id;
		} );

		// Compare against continuous motion at the viewer's frame time, even between owner frames.
		var start = sim.Now;
		float Position() => (float)((sim.Now - start) * Speed);
		var moves = 0;
		void Move()
		{
			// The half millisecond is for the frame that lands exactly on it
			if ( movesPerSecond > 0 && (sim.Now - start + 0.0005) * movesPerSecond < moves )
				return;

			moves++;
			owner.Scene.Directory.FindByGuid( id ).WorldPosition = new Vector3( Position(), 0, 0 );
		}

		using var move = owner.Scene.AddHook( GameObjectSystem.Stage.StartUpdate, 0, Move, nameof( InterpolationTests ), nameof( Move ) );
		sim.RunSeconds( movesPerSecond > 0 ? 4 : 2 );

		var delay = 0.0;
		var stalls = 0;
		var frames = 0;
		var last = float.NaN;
		var lastMoved = false;
		var speeds = new List<double>();

		void Observe()
		{
			var seen = viewer.Scene.Directory.FindByGuid( id ).WorldPosition.x;
			delay += (Position() - seen) / Speed;
			frames++;

			if ( seen == last )
				stalls++;
			else if ( lastMoved )
				speeds.Add( (seen - last) / RealTime.Delta );

			lastMoved = seen != last && !float.IsNaN( last );
			last = seen;
		}

		using var observe = viewer.Scene.AddHook( GameObjectSystem.Stage.FinishUpdate, 0, Observe, nameof( InterpolationTests ), nameof( Observe ) );
		sim.RunSeconds( seconds );

		var mean = speeds.Average();
		var spread = Math.Sqrt( speeds.Average( s => (s - mean) * (s - mean) ) ) / mean;
		return new Seen( delay / frames, stalls / (double)frames, spread );
	}

	static NetSimulation Start( float loss, float jitter ) =>
		new( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f, Loss = loss, JitterSeconds = jitter } } );

	const double Frame = 1.0 / 60;

	/// <summary>
	/// About one update of buffer on a clean link. A lossy or jittery one grows it, never past 100 ms, and rarely stalls.
	/// </summary>
	[TestMethod]
	[DataRow( 0f, 0f )]
	[DataRow( 0.01f, 0.02f )]
	[DataRow( 0.05f, 0.01f )]
	public void HostOwnedObjectBuffersWhatTheLinkNeeds( float loss, float jitter )
	{
		using var sim = Start( loss, jitter );
		var a = sim.Join();

		var seen = Measure( sim, sim.Host, a );
		Console.WriteLine( $"{loss:P0} loss, {jitter * 1000} ms jitter: {seen.DelaySeconds * 1000:F0} ms behind, {seen.Stalls:P1} frames stalled" );

		var most = loss == 0 && jitter == 0 ? 0.05 + 1.0 / 30 + 0.002 : 0.05 + 0.1 + Frame + 0.002;
		Assert.IsTrue( seen.DelaySeconds < most, $"{seen.DelaySeconds * 1000:F0} ms behind" );
		Assert.IsTrue( seen.Stalls < 0.01, $"{seen.Stalls:P1} frames stalled" );
	}

	/// <summary>
	/// Through the host, so one more link and a host frame.
	/// </summary>
	[TestMethod]
	public void ClientOwnedObjectThroughTheHost()
	{
		using var sim = Start( 0.01f, 0.01f );
		var a = sim.Join();
		var b = sim.Join();

		var seen = Measure( sim, a, b );
		Console.WriteLine( $"through the host: {seen.DelaySeconds * 1000:F0} ms behind, {seen.Stalls:P1} frames stalled" );

		Assert.IsTrue( seen.DelaySeconds < 0.1 + 0.1 + 2 * Frame + 0.002, $"{seen.DelaySeconds * 1000:F0} ms behind" );
		Assert.IsTrue( seen.Stalls < 0.01, $"{seen.Stalls:P1} frames stalled" );
	}

	/// <summary>
	/// Jitter on both links through the host is more than two updates of buffer covered. The buffer grows for it, and
	/// shrinks back once the link is clean.
	/// </summary>
	[TestMethod]
	public void BufferFollowsTheLink()
	{
		using var sim = Start( 0, 0.04f );
		var a = sim.Join();
		var b = sim.Join();

		var jittery = Measure( sim, a, b );
		Console.WriteLine( $"40 ms jitter: {jittery.DelaySeconds * 1000:F0} ms behind, {jittery.Stalls:P1} frames stalled" );
		Assert.IsTrue( jittery.Stalls < 0.005, $"{jittery.Stalls:P1} frames stalled" );

		sim.Transport.Settings = new SimLinkSettings { LatencySeconds = 0.05f };
		sim.RunSeconds( 10 );

		var clean = Measure( sim, a, b );
		Console.WriteLine( $"then clean: {clean.DelaySeconds * 1000:F0} ms behind, {clean.Stalls:P1} frames stalled" );
		Assert.IsTrue( clean.DelaySeconds < 0.1 + 1.0 / 30 + Frame + 0.002, $"{clean.DelaySeconds * 1000:F0} ms behind" );
	}

	/// <summary>
	/// A ~150 ping route that stalls a few times a second, holding what was sent meanwhile, like busy Steam routes.
	/// </summary>
	internal static SimLinkSettings HiccupLink( float perSecond, float seconds = 0.06f ) =>
		new() { LatencySeconds = 0.075f, JitterSeconds = 0.005f, HiccupsPerSecond = perSecond, HiccupSeconds = seconds };

	/// <summary>
	/// The buffer covers most update gaps rather than every stall, so on a link that stalls three times a second it
	/// stays well under the cap and accepts the odd stalled frame.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void HiccupLinkBuffersMostGaps( int seed )
	{
		// Its numbers are for 60 updates a second
		using var rate = new UpdateRateScope( 60 );
		using var sim = new NetSimulation( new NetSimSettings { Seed = seed, Link = HiccupLink( 3 ) } );
		var a = sim.Join();

		var seen = Measure( sim, sim.Host, a, 20 );
		Console.WriteLine( $"3 hiccups/s: {seen.DelaySeconds * 1000:F0} ms behind, {seen.Stalls:P1} frames stalled" );

		Assert.IsTrue( seen.DelaySeconds < 0.075 + 0.06, $"{seen.DelaySeconds * 1000:F0} ms behind" );
		Assert.IsTrue( seen.Stalls < 0.03, $"{seen.Stalls:P1} frames stalled" );
	}

	/// <summary>
	/// Run with SBOX_NETSIM_BENCH=1 to compare frame delay and stalls on links that stall a few times a second.
	/// Each row averages five seeds.
	/// </summary>
	[TestMethod]
	public void HiccupLinkBenchmark()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_BENCH" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_BENCH=1" );

		Console.WriteLine( "hiccups/s, hiccup ms, owner, ms behind, stalled frames, speed CV" );

		foreach ( var (perSecond, seconds) in new[] { (0f, 0f), (1f, 0.06f), (3f, 0.06f), (6f, 0.06f), (3f, 0.1f) } )
			foreach ( var throughHost in new[] { false, true } )
			{
				var runs = new List<Seen>();
				for ( var seed = 1; seed <= 5; seed++ )
				{
					using var sim = new NetSimulation( new NetSimSettings { Seed = seed, Link = HiccupLink( perSecond, seconds ) } );
					var a = sim.Join();
					runs.Add( throughHost ? Measure( sim, a, sim.Join(), 20 ) : Measure( sim, sim.Host, a, 20 ) );
				}

				Console.WriteLine( $"{perSecond} {seconds * 1000} {(throughHost ? "client" : "host")} " +
					$"{runs.Average( r => r.DelaySeconds ) * 1000:F1} {runs.Average( r => r.Stalls ):P2} {runs.Average( r => r.SpeedSpread ):P2}" );
			}
	}

	/// <summary>
	/// Something moved every frame, so there's always a packet at the update rate, like in a game.
	/// </summary>
	static IDisposable KeepBusy( SimPeer owner )
	{
		var busy = owner.Scene.CreateObject();
		busy.NetworkSpawn();

		var y = 0f;
		void Move() => busy.WorldPosition = new Vector3( 0, y++, 0 );
		return owner.Scene.AddHook( GameObjectSystem.Stage.StartUpdate, 0, Move, nameof( InterpolationTests ), nameof( KeepBusy ) );
	}

	/// <summary>
	/// Something its owner moves less often than updates go out, like an NPC that is moved 10 times a second. It keeps
	/// moving between two poses, shown later by as much as they're further apart than updates are.
	/// </summary>
	[TestMethod]
	[DataRow( 15f, 0f, 0f )]
	[DataRow( 10f, 0f, 0f )]
	[DataRow( 5f, 0f, 0f )]
	[DataRow( 3f, 0f, 0f )]
	[DataRow( 10f, 0.02f, 0.01f )]
	[DataRow( 5f, 0.02f, 0.01f )]
	public void SlowlyMovedObjectKeepsMoving( float movesPerSecond, float loss, float jitter )
	{
		using var sim = Start( loss, jitter );
		var viewer = sim.Join();
		using var busy = sim.As( sim.Host, () => KeepBusy( sim.Host ) );

		var seen = Measure( sim, sim.Host, viewer, 20, movesPerSecond );
		Console.WriteLine( $"{movesPerSecond} moves/s, {loss:P0} loss, {jitter * 1000} ms jitter: {seen.DelaySeconds * 1000:F0} ms behind, {seen.Stalls:P1} frames stalled, speed varies {seen.SpeedSpread:P0}" );

		// A lost pose only comes again after a round trip
		Assert.IsTrue( seen.Stalls < (loss > 0 ? 0.08 : 0.01), $"{seen.Stalls:P1} frames stalled" );
		Assert.IsTrue( seen.DelaySeconds < 0.05 + 0.1 + 1.0 / movesPerSecond, $"{seen.DelaySeconds * 1000:F0} ms behind" );
	}

	/// <summary>
	/// An object that is moved less often doesn't make the others on the same connection later.
	/// </summary>
	[TestMethod]
	public void SlowlyMovedObjectDoesNotDelayOthers()
	{
		double Behind( bool slow )
		{
			using var sim = Start( 0, 0 );
			var viewer = sim.Join();
			using var busy = sim.As( sim.Host, () => KeepBusy( sim.Host ) );
			if ( slow ) Measure( sim, sim.Host, viewer, 4, 5 );
			return Measure( sim, sim.Host, viewer ).DelaySeconds;
		}

		Assert.AreEqual( Behind( false ), Behind( true ), 0.002 );
	}

	/// <summary>
	/// After standing still, movement starts smoothly instead of jumping to the first new update and waiting there.
	/// </summary>
	[TestMethod]
	public void ResumesWithoutJumping()
	{
		using var sim = Start( 0, 0 );
		var a = sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "mover" );
			go.NetworkSpawn();
			return go.Id;
		} );

		var x = 0f;
		var step = Speed * sim.FrameTime;
		float Seen() => sim.As( a, () => Game.ActiveScene.Directory.FindByGuid( id ).WorldPosition.x );
		void Move() => sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( id ).WorldPosition = new Vector3( x += step, 0, 0 ) );

		sim.Run( 60, _ => Move() );
		sim.RunSeconds( 1 );

		var last = Seen();
		var moved = false;

		for ( var i = 0; i < 30; i++ )
		{
			Move();
			sim.Step();

			var seen = Seen();
			Assert.IsTrue( seen - last < step * 1.5f, $"jumped {seen - last} in frame {i}" );
			Assert.IsFalse( moved && seen == last, $"stopped in frame {i}" );

			moved |= seen != last;
			last = seen;
		}

		Assert.IsTrue( moved );
	}

	/// <summary>
	/// A fixed buffer adds to delivery time regardless of the viewer's frame length.
	/// </summary>
	[TestMethod]
	[DataRow( 60f, 60f )]
	[DataRow( 60f, 144f )]
	[DataRow( 144f, 60f )]
	public void FixedInterpolationTime( float hostRate, float clientRate )
	{
		// Its numbers are for 60 updates a second
		using var rate = new UpdateRateScope( 60 );
		Networking.InterpolationTimeOverride = 0.1f;

		try
		{
			using var sim = new NetSimulation( new NetSimSettings
			{
				FrameRate = hostRate,
				ClientFrameRate = clientRate,
				Link = new SimLinkSettings { LatencySeconds = 0.05f }
			} );
			var viewer = sim.Join();

			var seen = Measure( sim, sim.Host, viewer );

			// At 60 Hz the link takes exactly three frames. With mismatched rates a packet
			// can spend up to one more frame waiting for the viewer to process it.
			var expected = sim.Transport.Settings.LatencySeconds + Networking.InterpolationTimeOverride;
			var receiveWait = hostRate == clientRate ? 0 : 1.0 / clientRate;
			Assert.IsTrue( seen.DelaySeconds >= expected - 0.002 && seen.DelaySeconds <= expected + receiveWait + 0.002,
				$"Viewer is {seen.DelaySeconds * 1000:F1} ms behind at {hostRate} → {clientRate} fps" );
		}
		finally
		{
			Networking.InterpolationTimeOverride = 0;
		}
	}

	/// <summary>
	/// Updates go out at the update rate whatever the frame rate, not at the first frame after each interval.
	/// </summary>
	[TestMethod]
	[DataRow( 45f )]
	[DataRow( 60f )]
	[DataRow( 144f )]
	public void SendsAtTheUpdateRate( float fps )
	{
		// At most one a frame
		Assert.AreEqual( MathF.Min( Networking.UpdateRate, fps ), ClustersPerSecond( fps ), 0.5, $"{fps} fps" );
	}

	/// <summary>
	/// The server's <c>net_update_rate</c> sets how often updates go out, 30 a second by default. The project setting
	/// that used to does nothing.
	/// </summary>
	[TestMethod]
	public void ServerConVarSetsTheUpdateRate()
	{
		Assert.AreEqual( 30f, Networking.DefaultUpdateRate );

#pragma warning disable CS0618 // the obsolete setting is what's being checked
		var setting = ProjectSettings.Networking.UpdateRate;
		ProjectSettings.Networking.UpdateRate = 60;
		try
		{
			using var rate = new UpdateRateScope( 20 );
			Assert.AreEqual( 20, ClustersPerSecond( 120 ), 0.5 );
		}
		finally
		{
			ProjectSettings.Networking.UpdateRate = setting;
		}
#pragma warning restore CS0618
	}

	/// <summary>
	/// Snapshot clusters a second the host sends for one object moved every frame.
	/// </summary>
	static double ClustersPerSecond( float fps )
	{
		using var sim = new NetSimulation( new NetSimSettings { FrameRate = fps } );
		sim.Join();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "mover" );
			go.NetworkSpawn();
			return go.Id;
		} );

		var x = 0f;
		void Move() => sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( id ).WorldPosition = new Vector3( x += 1, 0, 0 ) );

		sim.Run( (int)fps, _ => Move() );
		sim.ResetCounters();
		sim.Run( (int)(fps * 10), _ => Move() );

		return sim.Host.Sent.ByType[Sandbox.Network.InternalMessageType.DeltaSnapshotCluster].Messages / 10.0;
	}
}
