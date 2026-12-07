namespace NetSim;

/// <summary>
/// Objects moved in fixed update reach other peers as evenly as objects moved every frame.
/// </summary>
[TestClass]
public class TransformTimingTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	const float Speed = 300;

	public sealed class FixedMover : Component
	{
		public double StartAt;
		public double StopAt = double.MaxValue;

		// After stopping: one correction from a frame update, then spinning every frame until this time
		public float CorrectBy;
		public double SpinUntil;
		public bool SpinWhileMoving;
		bool _corrected;

		protected override void OnFixedUpdate()
		{
			if ( !IsProxy && Time.Now >= StartAt && Time.Now < StopAt )
				WorldPosition = new Vector3( (float)(Time.Now - StartAt) * Speed, 0, 0 );
		}

		protected override void OnUpdate()
		{
			if ( SpinWhileMoving && !IsProxy )
				WorldRotation = Rotation.FromYaw( (float)Time.Now * 90 );

			if ( IsProxy || Time.Now < StopAt ) return;

			if ( !_corrected && CorrectBy != 0 )
			{
				WorldPosition += new Vector3( CorrectBy, 0, 0 );
				_corrected = true;
			}

			if ( Time.Now < SpinUntil )
				WorldRotation = Rotation.FromYaw( (float)Time.Now * 90 );
		}
	}

	static Guid SpawnMover( NetSimulation sim, double startIn = 0, double stopIn = double.MaxValue, float correctBy = 0, double spinFor = 0, bool spinWhileMoving = false ) => sim.As( sim.Host, () =>
	{
		var go = new GameObject( true, "mover" );
		go.WorldPosition = new Vector3( 0, 0, 1 );
		var mover = go.Components.Create<FixedMover>();
		mover.StartAt = Time.Now + startIn;
		mover.StopAt = Time.Now + stopIn;
		mover.CorrectBy = correctBy;
		mover.SpinUntil = Time.Now + stopIn + spinFor;
		mover.SpinWhileMoving = spinWhileMoving;
		go.NetworkSpawn();
		return go.Id;
	} );

	static float SeenX( NetSimulation sim, SimPeer peer, Guid id ) => sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( id ).WorldPosition.x );
	static Transform Seen( NetSimulation sim, SimPeer peer, Guid id ) => sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( id ).WorldTransform );

	static void AssertSameTransform( NetSimulation sim, SimPeer client, Guid id )
	{
		var host = Seen( sim, sim.Host, id );
		var seen = Seen( sim, client, id );
		// Positions go in 1/32 unit steps
		Assert.IsTrue( host.Position.Distance( seen.Position ) < 0.03f && host.Rotation.Distance( seen.Rotation ) < 0.01f, $"host {host}, client {seen}" );
	}

	readonly record struct Motion( double MeanAge, double P95Age, double SpeedSpread, double Stalls, double BytesPerSecond );

	/// <summary>
	/// The fixed mover starts at x = 0. Its displayed x / speed tells us how much of
	/// the trajectory the client has seen, independent of the client's scene clock.
	/// </summary>
	static Motion Measure( NetSimulation sim, SimPeer client, Guid id, double started, int seconds )
	{
		var speeds = new List<double>();
		var ages = new List<double>();
		var last = SeenX( sim, client, id );
		var stalls = 0;

		void Observe()
		{
			var x = Game.ActiveScene.Directory.FindByGuid( id ).WorldPosition.x;
			ages.Add( sim.Now - started - x / Speed );
			speeds.Add( (x - last) / RealTime.Delta );
			if ( x == last ) stalls++;
			last = x;
		}

		using var hook = client.Scene.AddHook( GameObjectSystem.Stage.FinishUpdate, 0, Observe, nameof( TransformTimingTests ), nameof( Observe ) );
		sim.ResetCounters();
		var start = sim.Now;
		sim.RunSeconds( seconds );

		if ( sim.Settings.ClientFrameRate is float rate && sim.Settings.FrameTimeJitter == 0 )
			Assert.AreEqual( seconds * rate, speeds.Count, "Expected a sample for every client frame" );

		var mean = speeds.Average();
		var spread = Math.Sqrt( speeds.Average( s => (s - mean) * (s - mean) ) ) / mean;
		var sent = sim.Host.Sent;
		ages.Sort();
		return new Motion( ages.Average(), ages[(int)Math.Ceiling( ages.Count * 0.95 ) - 1], spread,
			stalls / (double)speeds.Count, (sent.Bytes + sent.DroppedBytes) / (sim.Now - start) );
	}

	/// <summary>
	/// Run with SBOX_NETSIM_BENCH=1 to compare fixed-step motion across links and frame rates.
	/// Each row averages five runs, including all host traffic to one client before packet loss.
	/// </summary>
	[TestMethod]
	public void FixedMotionBenchmark()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_BENCH" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_BENCH=1" );

		Console.WriteLine( $"Physics {ProjectSettings.Physics.FixedUpdateFrequency} Hz, network {ProjectSettings.Networking.UpdateRate} Hz" );
		Console.WriteLine( "Host/client fps, link ms, jitter ms, loss, mean ms, p95 ms, speed CV, stalls, host B/s" );

		foreach ( var (host, viewer) in new[] { (60, 60), (60, 144), (144, 60), (144, 144), (45, 144) } )
			foreach ( var (latency, jitter, loss) in new[] { (0, 0, 0f), (50, 0, 0f), (50, 10, 0f), (50, 0, 0.05f), (50, 10, 0.05f) } )
			{
				var motion = MeasureFixedMotion( host, viewer, latency, jitter, loss );
				Console.WriteLine( $"{host}/{viewer} {latency} {jitter} {loss:P0} {motion.MeanAge * 1000:F2} {motion.P95Age * 1000:F2} " +
					$"{motion.SpeedSpread:P2} {motion.Stalls:P3} {motion.BytesPerSecond:F0}" );
			}
	}

	/// <summary>
	/// Change the link without reconnecting. Report each second separately so the
	/// first stalls and the time to shed extra delay aren't hidden by a long average.
	/// </summary>
	[TestMethod]
	[DataRow( 60 )]
	[DataRow( 144 )]
	public void FixedMotionTransitionBenchmark( int host )
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_BENCH" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_BENCH=1" );

		const int viewer = 144;
		var clean = new SimLinkSettings { LatencySeconds = 0.05f };
		var lossy = clean with { Loss = 0.05f, JitterSeconds = 0.01f };

		Console.WriteLine( "Host/client fps, seed, link, second, mean ms, p95 ms, speed CV, stalled frames" );

		for ( int seed = 1; seed <= 10; seed++ )
		{
			using var sim = new NetSimulation( new NetSimSettings
			{
				Seed = seed,
				FrameRate = host,
				ClientFrameRate = viewer,
				Link = clean
			} );

			sim.Host.Headless = host == 60;
			var client = sim.Join();
			var started = sim.Now;
			var id = SpawnMover( sim );

			// Vary the onset relative to the estimator's window.
			sim.RunSeconds( 12 + seed * 0.3f );

			Motion Record( string phase, SimLinkSettings link, int seconds )
			{
				sim.Transport.Settings = link;
				Motion motion = default;

				for ( int second = 1; second <= seconds; second++ )
				{
					motion = Measure( sim, client, id, started, 1 );
					Console.WriteLine( $"{host}/{viewer} {seed} {phase} {second} {motion.MeanAge * 1000:F2} {motion.P95Age * 1000:F2} " +
						$"{motion.SpeedSpread:P2} {motion.Stalls * viewer:F0}" );
				}

				return motion;
			}

			var before = Record( "clean", clean, 1 );
			Record( "loss", lossy, 20 );
			var after = Record( "recovery", clean, 20 );

			Assert.AreEqual( before.MeanAge, after.MeanAge, 0.005, $"Seed {seed} did not return to the clean delay" );
			Assert.AreEqual( 0, after.Stalls, $"Seed {seed} still stalled after recovery" );
		}
	}

	/// <summary>
	/// Run with SBOX_NETSIM_BENCH=1 to compare fixed-step motion on links that stall a few times a second.
	/// </summary>
	[TestMethod]
	public void FixedMotionHiccupBenchmark()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_BENCH" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_BENCH=1" );

		Console.WriteLine( "Host/client fps, hiccups/s, hiccup ms, mean ms, p95 ms, speed CV, stalls" );

		foreach ( var (host, viewer) in new[] { (60, 144), (144, 144) } )
			foreach ( var (perSecond, seconds) in new[] { (0f, 0f), (1f, 0.06f), (3f, 0.06f), (6f, 0.06f), (3f, 0.1f) } )
			{
				var motion = MeasureFixedMotion( host, viewer, InterpolationTests.HiccupLink( perSecond, seconds ) );
				Console.WriteLine( $"{host}/{viewer} {perSecond} {seconds * 1000} {motion.MeanAge * 1000:F2} {motion.P95Age * 1000:F2} " +
					$"{motion.SpeedSpread:P2} {motion.Stalls:P3}" );
			}
	}

	static Motion MeasureFixedMotion( int host, int viewer, int latency, int jitter, float loss ) =>
		MeasureFixedMotion( host, viewer, new SimLinkSettings { LatencySeconds = latency / 1000f, JitterSeconds = jitter / 1000f, Loss = loss } );

	static Motion MeasureFixedMotion( int host, int viewer, SimLinkSettings link )
	{
		var runs = new List<Motion>();
		for ( int seed = 1; seed <= 5; seed++ )
		{
			using var sim = new NetSimulation( new NetSimSettings
			{
				Seed = seed,
				FrameRate = host,
				ClientFrameRate = viewer,
				Link = link
			} );

			sim.Host.Headless = host == 60;
			var client = sim.Join();
			var started = sim.Now;
			var id = SpawnMover( sim );
			sim.RunSeconds( 10 );
			runs.Add( Measure( sim, client, id, started, 30 ) );
		}

		return new Motion( runs.Average( r => r.MeanAge ), runs.Average( r => r.P95Age ),
			runs.Average( r => r.SpeedSpread ), runs.Average( r => r.Stalls ), runs.Average( r => r.BytesPerSecond ) );
	}

	/// <summary>
	/// Bursts should not repeatedly stall playback or push it up to the maximum delay.
	/// Check both headless and listen hosts on the same links as the benchmark.
	/// </summary>
	[TestMethod]
	[DataRow( 60 )]
	[DataRow( 144 )]
	public void FixedMotionStaysSmoothUnderLoss( int host )
	{
		var motion = MeasureFixedMotion( host, 144, 50, 10, 0.05f );
		Assert.IsTrue( motion.MeanAge < 0.135, $"Mean age {motion.MeanAge * 1000:F2} ms" );
		Assert.IsTrue( motion.SpeedSpread < 0.045, $"Speed varies by {motion.SpeedSpread:P2}" );
		Assert.IsTrue( motion.Stalls < 0.0005, $"Stalled on {motion.Stalls:P3} of frames" );
	}

	[TestMethod]
	[DataRow( 60f, 0f, false )]
	[DataRow( 144f, 0f, false )]
	[DataRow( 144f, 0.3f, false )]
	[DataRow( 60f, 0.3f, true )]
	public void FixedUpdateMoverIsSmoothForClients( float fps, float frameJitter, bool headless ) => Smooth( fps, frameJitter, headless, 30 );

	/// <summary>
	/// The receiver should see one completed pose per physics step, even though the
	/// host sends more often. Interpolation should only add the requested buffer.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void FixedPosesKeepTheirSimulationTime( bool headless )
	{
		var previous = Networking.InterpolationTimeOverride;
		Networking.InterpolationTimeOverride = 0.1f;

		try
		{
			using var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
			sim.Host.Headless = headless;
			var client = sim.Join();
			var started = sim.Now;
			var id = SpawnMover( sim );
			sim.RunSeconds( 10 );

			var motion = Measure( sim, client, id, started, 3 );
			Console.WriteLine( $"Pose age {motion.MeanAge * 1000:F2} ms, speed variation {motion.SpeedSpread:P2}" );
			Assert.AreEqual( 0.15, motion.MeanAge, 0.002 );
			Assert.IsTrue( motion.SpeedSpread < 0.01 );
			Assert.AreEqual( 0, motion.Stalls );

			var packets = sim.Host.Sent.ByType[Sandbox.Network.InternalMessageType.DeltaSnapshotCluster].Messages;
			Assert.AreEqual( 3 * ProjectSettings.Physics.FixedUpdateFrequency, packets, 1 );
		}
		finally
		{
			Networking.InterpolationTimeOverride = previous;
		}
	}

	/// <summary>
	/// The adaptive buffer covers gaps between steps without replaying a full sender step.
	/// </summary>
	[TestMethod]
	public void FastClientPlaysFixedPosesWithoutStalling()
	{
		using var sim = new NetSimulation( new NetSimSettings
		{
			FrameRate = 60,
			ClientFrameRate = 144,
			Link = new SimLinkSettings { LatencySeconds = 0.05f }
		} );

		sim.Host.Headless = true;
		var client = sim.Join();
		var started = sim.Now;
		var id = SpawnMover( sim );
		sim.RunSeconds( 10 );

		var motion = Measure( sim, client, id, started, 6 );
		Assert.IsTrue( motion.MeanAge <= 0.085, $"Pose is {motion.MeanAge * 1000:F2} ms behind" );
		Assert.IsTrue( motion.SpeedSpread < 0.01, $"Speed varies by {motion.SpeedSpread:P2}" );
		Assert.AreEqual( 0, motion.Stalls );
		Assert.IsTrue( motion.BytesPerSecond <= 2853, $"Host sent {motion.BytesPerSecond:F0} B/s" );
	}

	/// <summary>
	/// Network updates faster than physics: some updates carry no new fixed step.
	/// </summary>
	[TestMethod]
	public void FixedUpdateMoverIsSmoothWhenSendingFasterThanPhysics() => Smooth( 144, 0.3f, false, 60 );

	/// <summary>
	/// Sample every rendered client frame, including those between host frames.
	/// </summary>
	[TestMethod]
	[DataRow( 60f, 144f, 0f, true )]
	[DataRow( 144f, 60f, 0f, false )]
	[DataRow( 45f, 144f, 0f, false )]
	[DataRow( 60f, 144f, 0.3f, true )]
	public void FixedUpdateMoverIsSmoothAtDifferentFrameRates( float hostRate, float clientRate, float jitter, bool headless )
		=> Smooth( hostRate, jitter, headless, 60, clientRate: clientRate );

	/// <summary>
	/// Rotation set every frame while position moves in fixed update, the rotation setter carries the interpolated position.
	/// </summary>
	[TestMethod]
	public void FixedUpdateMoverIsSmoothWhileRotatingEveryFrame() => Smooth( 144, 0.3f, false, 30, spinWhileMoving: true );

	static void Smooth( float fps, float frameJitter, bool headless, int updateRate, bool spinWhileMoving = false, float? clientRate = null )
	{
		var rate = ProjectSettings.Networking.UpdateRate;
		ProjectSettings.Networking.UpdateRate = updateRate;
		try
		{
			using var sim = new NetSimulation( new NetSimSettings
			{
				FrameRate = fps,
				ClientFrameRate = clientRate,
				FrameTimeJitter = frameJitter,
				Link = new SimLinkSettings { LatencySeconds = 0.05f }
			} );
			var client = sim.Join();
			sim.Host.Headless = headless;

			var started = sim.Now;
			var id = SpawnMover( sim, spinWhileMoving: spinWhileMoving );
			sim.RunSeconds( 3 );

			var spread = Measure( sim, client, id, started, 6 ).SpeedSpread;
			Assert.IsTrue( spread < 0.05, $"client sees the speed vary by {spread:P1}" );
		}
		finally
		{
			ProjectSettings.Networking.UpdateRate = rate;
		}
	}

	public sealed class FixedSpawner : Component
	{
		public Guid SpawnedId;

		protected override void OnFixedUpdate()
		{
			if ( SpawnedId != Guid.Empty ) return;

			var go = new GameObject( true, "spawned" );
			go.NetworkSpawn();
			go.WorldPosition = new Vector3( 500, 0, 0 );
			SpawnedId = go.Id;
		}
	}

	/// <summary>
	/// An object spawned and placed in fixed update snaps there for the owner, so it's sent there too, not partway from where it was created.
	/// </summary>
	[TestMethod]
	public void ObjectPlacedInFixedUpdateIsSentWhereItSnapped()
	{
		using var sim = new NetSimulation( new NetSimSettings { FrameRate = 144, Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
		sim.Join();
		sim.RunSeconds( 1 );

		var spawner = sim.As( sim.Host, () => new GameObject( true, "spawner" ).Components.Create<FixedSpawner>() );
		while ( sim.As( sim.Host, () => spawner.SpawnedId ) == Guid.Empty )
			sim.Step();

		var sent = sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( spawner.SpawnedId )._net.SampleLocal( Time.NowDouble ).Position.x );
		Assert.AreEqual( 500, sent, 0.01f );
	}

	[TestMethod]
	public void ObjectSpawnedWhileMovingNeverMovesBack()
	{
		using var sim = new NetSimulation( new NetSimSettings { FrameRate = 144, FrameTimeJitter = 0.3f, Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
		var id = SpawnMover( sim );
		sim.RunSeconds( 1 );

		var client = sim.Join();
		sim.RunSeconds( 0.5f );

		var last = SeenX( sim, client, id );
		for ( var i = 0; i < 2 * sim.Settings.FrameRate; i++ )
		{
			sim.Step();
			var x = SeenX( sim, client, id );
			Assert.IsTrue( x >= last - 0.01f, $"moved back from {last} to {x} on frame {i}" );
			last = x;
		}
	}

	/// <summary>
	/// A client that joined while the object sat still sees it move promptly once it does.
	/// </summary>
	[TestMethod]
	public void StillObjectMovesPromptlyAfterJoin()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
		var id = SpawnMover( sim, startIn: 3 );
		sim.RunSeconds( 1 );

		var client = sim.Join();
		sim.RunSeconds( 2.5f );

		Assert.IsTrue( SeenX( sim, client, id ) > Speed * 0.2f, $"client sees {SeenX( sim, client, id )} half a second after it started moving" );
	}

	/// <summary>
	/// Over a lossy link the object still ends where the owner left it.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	[DataRow( 4 )]
	[DataRow( 5 )]
	public void LossyLinkEndsWhereTheOwnerStopped( int seed )
	{
		using var sim = new NetSimulation( new NetSimSettings { Seed = seed, FrameRate = 144, Link = new SimLinkSettings { LatencySeconds = 0.05f, Loss = 0.2f } } );
		var client = sim.Join();
		var id = SpawnMover( sim, startIn: 0.5, stopIn: 2.5, spinFor: 1 );
		sim.RunSeconds( 6 );

		AssertSameTransform( sim, client, id );
	}

	/// <summary>
	/// A frame update correction right after fixed update moves still ends where the owner left it.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void FrameCorrectionAfterFixedMovesArrives( int seed )
	{
		var rate = ProjectSettings.Networking.UpdateRate;
		ProjectSettings.Networking.UpdateRate = 60;
		try
		{
			using var sim = new NetSimulation( new NetSimSettings { Seed = seed, FrameRate = 144, FrameTimeJitter = 0.3f, Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
			var client = sim.Join();
			var id = SpawnMover( sim, startIn: 0.5, stopIn: 1.5, correctBy: 50 );
			sim.RunSeconds( 3 );

			AssertSameTransform( sim, client, id );
		}
		finally
		{
			ProjectSettings.Networking.UpdateRate = rate;
		}
	}
}
