using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Sandbox.Physics;

namespace PhysicsTests;

/// <summary>
/// Scenes in <see cref="Box3dWorld"/> do what they did in native physics.
/// </summary>
[TestClass]
public class Box3dWorldTests
{
	internal static readonly string[] BodyTags = [null, "player", "ragdoll", "prop", "debris"];

	internal static PhysicsWorld CreateWorld( CollisionRules rules = null )
	{
		var world = new PhysicsWorld( new Box3dWorld() )
		{
			Gravity = Vector3.Down * 800,
			SubSteps = 4
		};
		if ( rules is not null )
			world.CollisionRules = rules;
		return world;
	}

	static void SetMaterial( PhysicsShape shape )
	{
		// The tests have no surfaces mounted and the two sides fall back to different ones
		shape.Friction = 0.6f;
		shape._shape.Elasticity = 0.2f;
	}

	/// <summary>
	/// Maths libraries differ in the last bits, which collisions magnify.
	/// </summary>
	static float Round( float value ) => MathF.Round( value * 64 ) / 64;

	/// <summary>
	/// Bumpy ground with a grid of mixed shapes above it.
	/// </summary>
	internal static PhysicsBody[] Populate( PhysicsWorld world, int count, bool tags = true, bool ground = true )
	{
		const int size = 60;
		const float spacing = 40;

		if ( ground )
		{
			var vertices = new List<Vector3>();
			var indices = new List<int>();
			for ( int y = 0; y <= size; y++ )
			{
				for ( int x = 0; x <= size; x++ )
					vertices.Add( new Vector3( (x - size / 2) * spacing, (y - size / 2) * spacing, Round( MathF.Sin( x * 0.7f ) * MathF.Cos( y * 0.5f ) * 30 ) ) );
			}

			for ( int y = 0; y < size; y++ )
			{
				for ( int x = 0; x < size; x++ )
				{
					var i = y * (size + 1) + x;
					indices.AddRange( [i, i + 1, i + size + 2, i + size + 2, i + size + 1, i] );
				}
			}

			SetMaterial( world.Body.AddMeshShape( vertices, indices ) );
		}

		var hull = new List<Vector3>();
		for ( int i = 0; i < 16; i++ )
			hull.Add( new Vector3( Round( MathF.Cos( i * 0.39f ) * 10 ), Round( MathF.Sin( i * 0.39f ) * 10 ), i % 2 == 0 ? 8 : -8 ) );

		var bodies = new PhysicsBody[count];
		for ( int i = 0; i < count; i++ )
		{
			var settings = new PhysicsBodySettings
			{
				BodyType = PhysicsBodyType.Dynamic,
				Position = new Vector3( (i % 40 - 20) * 30, (i / 40 % 25 - 12) * 30, 80 + i / 1000 * 40 ),
				// engine2 is built with fast math and normalizes most rotations to slightly different bits
				Rotation = i % 3 == 0 ? Rotation.Identity : new Rotation( 0.5f, 0.5f, 0.5f, 0.5f ),
				AngularVelocity = new Vector3( i % 7 - 3, i % 5 - 2, i % 3 - 1 )
			};

			var body = world._world.CreateBodyInternal( settings ).Owner;
			var shape = (i % 4) switch
			{
				0 => body.AddSphereShape( Vector3.Zero, 10 ),
				1 => body.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 9, 9, 9 ) ),
				2 => body.AddCapsuleShape( Vector3.Down * 8, Vector3.Up * 8, 6 ),
				_ => body.AddHullShape( Vector3.Zero, Rotation.Identity, hull )
			};
			SetMaterial( shape );
			if ( tags && BodyTags[i % BodyTags.Length] is { } tag )
				shape.Tags.Add( tag );
			bodies[i] = body;
		}

		return bodies;
	}

	internal static ulong Hash( PhysicsBody[] bodies )
	{
		ulong hash = 17;
		void Add( float value ) => hash = hash * 31 + BitConverter.SingleToUInt32Bits( value );

		foreach ( var body in bodies )
		{
			var (position, rotation, velocity) = (body.Position, body.Rotation, body.Velocity);
			Add( position.x ); Add( position.y ); Add( position.z );
			Add( rotation.x ); Add( rotation.y ); Add( rotation.z ); Add( rotation.w );
			Add( velocity.x ); Add( velocity.y ); Add( velocity.z );
		}

		return hash;
	}

	/// <summary>
	/// Bone physics makes, steps and deletes its worlds on animation workers, several at once.
	/// </summary>
	[TestMethod]
	public void WorldsCanBeMadeOnSeveralThreads()
	{
		var count = PhysicsWorldInternal.All.Count;
		var expected = DropBall();
		var wrong = 0;
		var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
		using var start = new System.Threading.Barrier( 8 );

		var threads = new System.Threading.Thread[start.ParticipantCount];
		for ( int i = 0; i < threads.Length; i++ )
		{
			threads[i] = new System.Threading.Thread( () =>
			{
				for ( int round = 0; round < 200; round++ )
				{
					start.SignalAndWait();
					try
					{
						if ( DropBall() != expected ) System.Threading.Interlocked.Increment( ref wrong );
					}
					catch ( Exception e )
					{
						errors.Enqueue( e );
					}
				}
			} );
			threads[i].Start();
		}
		foreach ( var thread in threads ) thread.Join();

		Assert.AreEqual( 0, errors.Count, errors.TryPeek( out var first ) ? first.ToString() : "" );
		Assert.AreEqual( 0, wrong );
		Assert.AreEqual( count, PhysicsWorldInternal.All.Count );
	}

	static ulong DropBall()
	{
		var world = new PhysicsWorld( new Box3dWorld( anyThread: true ) );

		var body = new PhysicsBody( world );
		body.AddSphereShape( Vector3.Zero, 4 );
		for ( int i = 0; i < 5; i++ ) world.Step( 0.02f );

		var hash = Hash( [body] );
		world.Delete();
		return hash;
	}

	static CollisionRules CreateRules()
	{
		var rules = new CollisionRules();
		rules.Deserialize( """
		{
		  "Defaults": { "solid": "Collide", "trigger": "Trigger", "ragdoll": "Unset", "player": "Unset", "debris": "Unset" },
		  "Pairs": [
		    { "a": "ragdoll", "b": "player", "r": "Ignore" },
		    { "a": "debris", "b": "debris", "r": "Ignore" },
		    { "a": "debris", "b": "player", "r": "Ignore" }
		  ]
		}
		""" );
		return rules;
	}

	static PhysicsBody[] PopulateAndStep( PhysicsWorld world, int count, int steps )
	{
		var bodies = Populate( world, count );
		for ( int i = 1; i <= steps; i++ )
			world.Step( i / 60.0, 1 / 60f, 1 );
		return bodies;
	}

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SimulationMatchesNative( bool useRules )
	{
		var recording = new PhysicsRecording();
		recording.Run( ( world, r ) =>
		{
			if ( useRules ) world.CollisionRules = CreateRules();
			foreach ( var body in PopulateAndStep( world, 150, 200 ) )
			{
				r.Add( "body", body );
				r.Add( "sleeping", body.Sleeping );
			}
		} );
		recording.Check( 0.001f, $"{nameof( SimulationMatchesNative )}.{(useRules ? "rules" : "plain")}" );
	}

	static PhysicsTraceBuilder[] CreateTraces( PhysicsWorld world, Vector3 from, Vector3 to ) =>
	[
		world.Trace.Ray( from, to ),
		world.Trace.Ray( from, to ).WithTag( "player" ),
		world.Trace.Ray( from, to ).WithAnyTags( "ragdoll", "prop" ),
		world.Trace.Ray( from, to ).WithoutTags( "ragdoll", "prop", "player" ),
		world.Trace.Ray( from, to ).WithTag( "nothing" ),
		world.Trace.Ray( from, to ).WithCollisionRules( "player" ),
		world.Trace.Ray( from, to ).WithCollisionRules( ["ragdoll", "debris"] ),
		world.Trace.Sphere( 6, from, to ),
		world.Trace.Sphere( 6, from, to ).WithoutTags( "prop" ),
		world.Trace.Box( new BBox( new Vector3( -5 ), new Vector3( 5 ) ), from, to ),
		world.Trace.Box( new BBox( new Vector3( -16, -16, 0 ), new Vector3( 16, 16, 72 ) ), from, to ),
		world.Trace.Capsule( new Capsule( Vector3.Zero, Vector3.Up * 30, 8 ), from, to ),
		world.Trace.Cylinder( 30, 8, from, to )
	];

	[TestMethod]
	public void TracesMatchNative() => PhysicsRecording.Compare( ( world, r ) =>
	{
		world.CollisionRules = CreateRules();
		var bodies = PopulateAndStep( world, 400, 60 );

		var random = new Random( 1 );
		var nudges = new Random( 3 );
		var hits = 0;
		for ( int i = 0; i < 80; i++ )
		{
			Vector3 Point( float z ) => new( random.Float( -700, 700 ), random.Float( -500, 500 ), z );
			var from = Point( random.Float( 0, 300 ) );
			var to = Point( random.Float( -100, 50 ) );
			var traces = CreateTraces( world, from, to );

			// A sweep can touch in several places at once, and rounding decides which one it returns
			var nudged = Enumerable.Range( 0, 16 ).Select( n =>
			{
				var nudge = new Vector3( nudges.Float( -1, 1 ), nudges.Float( -1, 1 ), nudges.Float( -1, 1 ) ) * (n % 2 == 0 ? 0.00001f : 0.0001f);
				return CreateTraces( world, from + nudge, to + nudge ).Select( x => x.Run() ).ToArray();
			} ).ToArray();

			for ( int t = 0; t < traces.Length; t++ )
			{
				var hit = traces[t].Run();
				var others = nudged.Select( x => x[t] ).Where( x => x.Hit == hit.Hit );
				r.Add( $"trace {t} {i}", hit, others );
				if ( !hit.Hit ) continue;

				hits++;
				r.Add( $"trace {t} {i} what", What( hit ), others.Select( What ) );
				Assert.IsTrue( hit.EndPosition.AlmostEqual( Vector3.Lerp( from, to, hit.Fraction ), 0.01f ) );
				Assert.IsTrue( hit.Direction.AlmostEqual( (to - from).Normal, 0.01f ) || hit.Fraction == 0 );
			}

			r.Add( $"all {i}", world.Trace.Ray( from, to ).RunAll().Length );
		}

		Assert.IsTrue( hits > 400, $"Only {hits} traces hit anything" );

		string What( PhysicsTraceResult hit ) => $"{hit.Triangle} {Array.IndexOf( bodies, hit.Body )} {string.Join( ',', BodyTags.Where( x => x is not null && hit.HasTag( x ) ) )}";
	} );

	[TestMethod]
	public void FilteredTracesMatchNative() => PhysicsRecording.Compare( ( world, r ) =>
	{
		PopulateAndStep( world, 400, 60 );

		var random = new Random( 2 );
		for ( int i = 0; i < 150; i++ )
		{
			var from = new Vector3( random.Float( -600, 600 ), random.Float( -400, 400 ), 300 );
			r.Add( $"trace {i}", world.Trace.Ray( from, from.WithZ( -100 ) ).WithFilter( x => !x.IsSphereShape && !x.IsMeshShape ).Run() );
		}

		// A filter that throws hits, and one that traces doesn't disturb the outer trace
		var start = new Vector3( 0, 0, 300 );
		Assert.IsTrue( world.Trace.Ray( start, start.WithZ( -100 ) ).WithFilter( _ => throw new Exception( "test" ) ).Run().Hit );
		Assert.IsTrue( world.Trace.Ray( start, start.WithZ( -100 ) )
			.WithFilter( x => world.Trace.Ray( start, start.WithZ( -100 ) ).WithFilter( _ => false ).Run().Hit || x.IsMeshShape ).Run().Hit );
	} );

	/// <summary>
	/// A filter can remove the shape it was given, or one that the trace has already hit.
	/// </summary>
	[TestMethod]
	public void FiltersCanRemoveShapes()
	{
		var world = CreateWorld();
		try
		{
			var seen = new List<PhysicsShape>();
			PhysicsTraceBuilder Trace( bool forward, Func<PhysicsShape, bool> filter )
			{
				foreach ( var body in world.Bodies.Where( x => x != world.Body ).ToArray() ) body.Remove();
				for ( int i = 0; i < 20; i++ )
					new PhysicsBody( world ) { Position = Vector3.Forward * i * 50 }.AddSphereShape( Vector3.Zero, 10 );

				seen.Clear();
				var (from, to) = (Vector3.Backward * 100, Vector3.Forward * 1100);
				return world.Trace.Ray( forward ? from : to, forward ? to : from ).WithFilter( x =>
				{
					seen.Add( x );
					return filter( x );
				} );
			}

			bool RemoveAndHit( PhysicsShape shape )
			{
				shape.Remove();
				return true;
			}

			Assert.AreEqual( 0, Trace( true, RemoveAndHit ).RunAll().Length );
			Assert.AreEqual( 20, seen.Count );
			Assert.IsFalse( Trace( true, RemoveAndHit ).Run().Hit );
			Assert.AreEqual( 20, seen.Count );

			// Hit the first shape, then remove it if there's a closer one
			var removed = 0;
			foreach ( var forward in new[] { true, false } )
			{
				var hit = Trace( forward, x =>
				{
					if ( seen.Count == 1 ) return true;
					if ( seen[0].IsValid() ) seen[0].Remove();
					return false;
				} ).Run();

				Assert.IsTrue( hit.Hit );
				Assert.AreEqual( seen[0].IsValid(), hit.Shape is not null );
				if ( hit.Shape is null ) removed++;
			}
			Assert.IsTrue( removed > 0 );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// Box3D has 64 category bits. A world with more kinds of shape than that has to filter the same way.
	/// </summary>
	[TestMethod]
	public void MoreClassesThanBits() => PhysicsRecording.Compare( ( world, r ) =>
	{
		world.CollisionRules = CreateRules();
		var bodies = Populate( world, 200 );
		for ( int i = 0; i < bodies.Length; i++ )
			bodies[i].Shapes.First().Tags.Add( $"unique{i}" );

		Assert.IsTrue( ((Box3dWorld)world._world).Classes.HasOverflow );

		for ( int i = 1; i <= 120; i++ )
			world.Step( i / 60.0, 1 / 60f, 1 );

		for ( int i = 0; i < bodies.Length; i++ )
		{
			r.Add( $"position {i}", bodies[i].Position );

			var from = bodies[i].Position + Vector3.Up * 200;
			var to = bodies[i].Position;
			var hit = world.Trace.Ray( from, to ).WithTag( $"unique{i}" ).Run();
			Assert.IsTrue( hit.Hit );
			Assert.AreEqual( bodies[i], hit.Body );
			r.Add( $"fractions {i}", hit.Fraction, world.Trace.Ray( from, to ).WithCollisionRules( "player" ).Run().Fraction );
		}
	} );

	/// <summary>
	/// Tags that come and go give their bits back.
	/// </summary>
	[TestMethod]
	public void UnusedClassesAreReused()
	{
		var world = CreateWorld( CreateRules() );

		try
		{
			var body = Populate( world, 20 )[0];
			var shape = body.Shapes.First();
			for ( int i = 0; i < 500; i++ )
			{
				shape.Tags.Add( $"temporary{i}" );
				var hit = world.Trace.Ray( body.Position + Vector3.Up * 100, body.Position ).WithTag( $"temporary{i}" ).Run();
				Assert.AreEqual( body, hit.Body );
				shape.Tags.Remove( $"temporary{i}" );
			}

			var classes = ((Box3dWorld)world._world).Classes;
			Assert.IsFalse( classes.HasOverflow );
			Assert.IsTrue( classes.Count <= CollisionClasses.Capacity );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A world that stays referenced keeps its whole scene in memory.
	/// </summary>
	[TestMethod]
	public void DeletedWorldsAreCollected()
	{
		var world = UseAndDelete();
		for ( int i = 0; i < 8 && world.IsAlive; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}
		Assert.IsFalse( world.IsAlive );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference UseAndDelete()
	{
		var world = CreateWorld();
		Populate( world, 50 );
		for ( int i = 0; i < 60; i++ ) world.Step( 1 / 60f );

		var inner = world._world;
		var bodies = new PhysicsBody[100];
		Assert.IsTrue( inner.FindBodiesInPhysics( Vector3.Zero, 2000, bodies ) > 0 );
		inner.FindInPhysics( new Sphere( Vector3.Zero, 2000 ) );
		inner.FindInPhysics( BBox.FromPositionAndSize( Vector3.Zero, 2000 ) );
		Assert.IsTrue( world.Trace.Ray( Vector3.Up * 500, Vector3.Down * 500 ).Run().Hit );

		world.Delete();
		return new WeakReference( inner );
	}

	[TestMethod]
	public void RemovedObjectsAreInvalid()
	{
		var world = CreateWorld();
		var bodies = Populate( world, 8 );
		var shape = bodies[0].Shapes.First();

		shape.Remove();
		Assert.IsFalse( shape.IsValid );
		Assert.AreEqual( 0, bodies[0].ShapeCount );

		var other = bodies[1].Shapes.First();
		bodies[1].Remove();
		Assert.IsFalse( bodies[1].IsValid );
		Assert.IsFalse( other.IsValid );

		world.Step( 1 / 60f );
		world.Delete();
		Assert.IsFalse( world.IsValid );
		Assert.IsFalse( bodies[2].IsValid );
	}
}

static class TraceFilterExtensions
{
	internal static PhysicsTraceBuilder WithFilter( this PhysicsTraceBuilder trace, Func<PhysicsShape, bool> filter )
	{
		trace.filterCallback = filter;
		return trace;
	}
}
