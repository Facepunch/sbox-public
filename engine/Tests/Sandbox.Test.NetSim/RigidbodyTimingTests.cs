namespace NetSim;

/// <summary>
/// Measure the pose displayed by a proxy against the host's native physics trajectory.
/// Run with SBOX_NETSIM_PHYSICS=1 and filter to RigidbodyTimingTests.
/// </summary>
[TestClass]
public class RigidbodyTimingTests
{
	const float Latency = 0.05f;
	const int Seconds = 20;

	enum Motion { Steady, Reversing, Joint }

	readonly record struct Pose( double Time, double X, double Other, double Collider = 0 );
	readonly record struct Result( double Lag, double Error, double ColliderGap, double JointError, double Repeats, double Bytes );

	float _previousDelay;
	UpdateRateScope _rate;

	/// <summary>
	/// Use native physics and start each test with adaptive playback.
	/// </summary>
	[TestInitialize]
	public void Init()
	{
		_previousDelay = Networking.InterpolationTimeOverride;
		if ( !TestInit.NativePhysics )
			Assert.Inconclusive( "Set SBOX_NETSIM_PHYSICS=1 to start native physics" );

		ThreadSafe.MarkMainThread();
		Networking.InterpolationTimeOverride = 0;

		// Its numbers are for 60 updates a second
		_rate = new UpdateRateScope( 60 );
	}

	/// <summary>
	/// Restore the process-wide buffer after each comparison.
	/// </summary>
	[TestCleanup]
	public void Cleanup()
	{
		Networking.InterpolationTimeOverride = _previousDelay;
		_rate?.Dispose();
		_rate = null;
	}

	/// <summary>
	/// A reversal can suppress a quantized position while the velocity still arrives.
	/// The next pose should stay on the same playback timeline.
	/// </summary>
	[TestMethod]
	[DataRow( 60, true )]
	[DataRow( 144, false )]
	public void ReversalsKeepAStableDelay( int host, bool headless )
	{
		var settings = new NetSimSettings
		{
			FrameRate = host,
			ClientFrameRate = 144,
			Link = new SimLinkSettings { LatencySeconds = Latency }
		};

		var result = Run( settings, headless, Motion.Reversing );
		Assert.IsTrue( result.Error < 0.5, $"Reversal RMS error {result.Error:F3} units" );
		Assert.IsTrue( result.Lag < 0.1, $"Lag {result.Lag * 1000:F2} ms" );
	}

	/// <summary>
	/// Compare adaptive playback with a constant buffer at the same observed lag.
	/// One fixed setting is shared by all seeds of a scenario.
	/// </summary>
	[TestMethod]
	public void RigidbodyPlaybackBenchmark()
	{
		Console.WriteLine( "Motion host/client mode link buffer(ms) lag(ms) RMS(units) collider-p95(units) joint-p95(units) repeated(%) B/s" );
		foreach ( var motion in Enum.GetValues<Motion>() )
			foreach ( var (host, viewer, headless) in new[] { (60, 144, true), (60, 144, false), (144, 144, false), (60, 60, true) } )
				foreach ( var loss in new[] { false, true } )
				{
					var settings = new NetSimSettings
					{
						FrameRate = host,
						ClientFrameRate = viewer,
						Link = new SimLinkSettings { LatencySeconds = Latency, JitterSeconds = loss ? 0.01f : 0, Loss = loss ? 0.05f : 0 }
					};

					var label = $"{motion} {host}/{viewer} {(headless ? "headless" : "listen")} {(loss ? "5%+10ms" : "clean")}";
					var runs = loss ? 5 : 1;

					Result Measure( float delay )
					{
						Networking.InterpolationTimeOverride = delay;
						var results = Enumerable.Range( 1, runs ).Select( seed => Run( settings with { Seed = seed }, headless, motion ) ).ToArray();
						return new Result( results.Average( x => x.Lag ), results.Average( x => x.Error ),
							results.Average( x => x.ColliderGap ), results.Average( x => x.JointError ),
							results.Average( x => x.Repeats ), results.Average( x => x.Bytes ) );
					}

					var adaptive = Measure( 0 );
					Print( label, "adaptive", adaptive );

					// Frame scheduling and clock alignment add to the configured link latency.
					// Correct for the measured difference and report the achieved lag either way.
					var budget = (float)adaptive.Lag - Latency;
					var control = Measure( budget );
					for ( var retry = 0; retry < 3 && Math.Abs( control.Lag - adaptive.Lag ) > 0.001; retry++ )
					{
						budget += (float)(adaptive.Lag - control.Lag);
						control = Measure( budget );
					}

					Print( label, $"{budget * 1000:F2}", control );
					Assert.AreEqual( adaptive.Lag, control.Lag, 0.001, label );
				}
	}

	static void Print( string label, string buffer, Result result )
	{
		Console.WriteLine( $"{label} {buffer} {result.Lag * 1000:F2} {result.Error:F3} {result.ColliderGap:F3} {result.JointError:F3} {result.Repeats * 100:F3} {result.Bytes:F0}" );
	}

	static Rigidbody SpawnBox( float x )
	{
		var go = new GameObject( true, "box" );
		go.WorldPosition = new Vector3( x, 0, 100 );
		var body = go.Components.Create<Rigidbody>();
		body.Gravity = false;
		body.LinearDamping = 0;
		go.Components.Create<BoxCollider>().Scale = new Vector3( 10, 10, 10 );
		go.NetworkSpawn();
		return body;
	}

	static Result Run( NetSimSettings settings, bool headless, Motion motion )
	{
		using var sim = new NetSimulation( settings );
		sim.Host.Headless = headless;
		var client = sim.Join();
		var start = sim.Now;
		var origin = sim.Host.Scene.TimeNow;
		var body = sim.As( sim.Host, () => SpawnBox( 0 ) );
		Rigidbody other = null;
		FixedJoint joint = null;

		if ( motion == Motion.Joint )
		{
			sim.As( sim.Host, () =>
			{
				other = SpawnBox( 30 );
				joint = body.GameObject.Components.Create<FixedJoint>();
				joint.Body = other.GameObject;
			} );
		}

		var truth = new List<Pose>();
		var seen = new List<Pose>();

		// Only drive velocity. The solver writes the pose and moves the second box.
		void Drive()
		{
			var t = Time.NowDouble - origin;
			var speed = motion == Motion.Steady ? 300 : 260 * Math.Cos( t * 4.1 ) + 125 * Math.Cos( t * 8.3 );
			body.Velocity = new Vector3( (float)speed, 0, 0 );
		}

		void RecordStep() => truth.Add( new Pose( Time.NowDouble - origin, body.PhysicsBody.Position.x, other?.PhysicsBody.Position.x ?? 0 ) );

		using var drive = sim.Host.Scene.AddHook( GameObjectSystem.Stage.StartFixedUpdate, 0, Drive, nameof( RigidbodyTimingTests ), nameof( Drive ) );
		using var record = sim.Host.Scene.AddHook( GameObjectSystem.Stage.FinishFixedUpdate, 0, RecordStep, nameof( RigidbodyTimingTests ), nameof( RecordStep ) );
		sim.RunSeconds( 10 );

		if ( motion == Motion.Joint )
			Assert.IsTrue( sim.As( sim.Host, () => joint.Body1 != null && joint.Body2 != null ) );

		var proxy = sim.As( client, () => Game.ActiveScene.Directory.FindByGuid( body.GameObject.Id ).Components.Get<Rigidbody>() );
		var second = other is null ? null : sim.As( client, () => Game.ActiveScene.Directory.FindByGuid( other.GameObject.Id ) );
		Assert.IsTrue( sim.As( client, () => proxy.IsProxy && proxy.PhysicsBody.IsValid() ) );

		void RecordFrame() => seen.Add( new Pose( sim.Now - start, proxy.WorldPosition.x, second?.WorldPosition.x ?? 0, proxy.PhysicsBody.Position.x ) );

		using var observe = client.Scene.AddHook( GameObjectSystem.Stage.FinishUpdate, 0, RecordFrame, nameof( RigidbodyTimingTests ), nameof( RecordFrame ) );
		sim.ResetCounters();
		sim.RunSeconds( Seconds );
		Assert.AreEqual( (int)(settings.ClientFrameRate.Value * Seconds), seen.Count );
		Assert.IsTrue( seen.Max( p => p.X ) - seen.Min( p => p.X ) > 60, "Proxy did not move" );

		var sent = sim.Host.Sent;
		return Compare( truth, seen, motion == Motion.Joint, (sent.Bytes + sent.DroppedBytes) / (double)Seconds );
	}

	// A single constant time shift separates delay from distortion, even at reversals
	// where dividing position by velocity would be meaningless.
	static Result Compare( List<Pose> truth, List<Pose> seen, bool joint, double bytes )
	{
		var frequency = ProjectSettings.Physics.FixedUpdateFrequency;
		// The complete search range, including the fine pass, must lie inside the trace.
		Assert.IsTrue( seen[0].Time - 0.251 >= truth[0].Time && seen[^1].Time - 0.029 < truth[^1].Time );

		(double X, double Other) Sample( double time )
		{
			var index = (time - truth[0].Time) * frequency;
			var i = (int)index;
			var a = truth[i];
			var b = truth[i + 1];
			var t = index - i;
			return (a.X + (b.X - a.X) * t, a.Other + (b.Other - a.Other) * t);
		}

		var best = double.MaxValue;
		double lag = 0;
		void Fit( double from, double to, double step )
		{
			for ( var delay = from; delay <= to; delay += step )
			{
				double sum = 0;
				foreach ( var frame in seen )
				{
					var error = frame.X - Sample( frame.Time - delay ).X;
					sum += error * error;
				}

				if ( sum >= best )
					continue;

				best = sum;
				lag = delay;
			}
		}

		Fit( 0.03, 0.25, 0.001 );
		Fit( lag - 0.001, lag + 0.001, 0.00005 );

		Assert.IsTrue( lag > 0.031 && lag < 0.249, $"Lag {lag:F4} reached the search boundary" );

		// At a reversal even a valid pose can repeat after quantization.
		var repeats = 0;
		var gaps = new double[seen.Count];
		var spacing = new double[seen.Count];
		for ( int i = 0; i < seen.Count; i++ )
		{
			var frame = seen[i];
			gaps[i] = Math.Abs( frame.X - frame.Collider );
			if ( i > 0 && frame.X == seen[i - 1].X )
				repeats++;

			if ( joint )
			{
				// The joint itself can flex, so compare against the solver's spacing.
				var pose = Sample( frame.Time - lag );
				spacing[i] = Math.Abs( (frame.Other - frame.X) - (pose.Other - pose.X) );
			}
		}

		Array.Sort( gaps );
		Array.Sort( spacing );
		var p95 = (int)Math.Ceiling( seen.Count * 0.95 ) - 1;
		return new Result( lag, Math.Sqrt( best / seen.Count ), gaps[p95], spacing[p95], repeats / (double)(seen.Count - 1), bytes );
	}
}
