using System;
using System.Collections.Generic;
using static PhysicsTests.PhysicsRecording;

namespace PhysicsTests;

/// <summary>
/// Bodies and shapes of <see cref="Box3dWorld"/> do what native physics did.
/// </summary>
[TestClass]
public class Box3dBodyTests
{
	static readonly Rotation FacingUp = Rotation.LookAt( Vector3.Up );
	static readonly Rotation Quarter = new( 0.5f, 0.5f, 0.5f, 0.5f );

	internal static void Steps( PhysicsWorld world, int count )
	{
		for ( int i = 0; i < count; i++ ) world.Step( 1 / 60f );
	}

	static PhysicsBody Box( PhysicsWorld world, Vector3 position, float size = 10, PhysicsBodyType type = PhysicsBodyType.Dynamic )
	{
		var body = new PhysicsBody( world ) { BodyType = type, Position = position };
		SetMaterial( body.AddBoxShape( Vector3.Zero, Rotation.Identity, size ) );
		return body;
	}

	internal static PhysicsShape SetMaterial( PhysicsShape shape )
	{
		shape.Friction = 0.6f;
		shape._shape.Elasticity = 0.1f;
		return shape;
	}

	internal static void AddGround( PhysicsWorld world ) => SetMaterial( world.Body.AddPlaneShape( Vector3.Zero, FacingUp, 1000 ) );

	[TestMethod]
	public void ShortCapsulesUseSphereGeometry()
	{
		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			var shape = body.AddCapsuleShape( Vector3.Zero, Vector3.Up * 0.1f, 2 );
			Assert.IsTrue( shape.IsSphereShape );
			Assert.AreEqual( Vector3.Up * 0.05f, shape.Sphere.Center );
			Assert.AreEqual( new Vector3( 4 ), shape.LocalBounds.Size );

			var longer = body.AddCapsuleShape( Vector3.Zero, Vector3.Up * 0.3f, 2 );
			Assert.IsTrue( longer.IsCapsuleShape );
			Assert.AreEqual( Vector3.Up * 0.3f, longer.Capsule.CenterB );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void PlanesMatchNative() => Compare( ( world, r ) =>
	{
		var ground = SetMaterial( world.Body.AddPlaneShape( new Vector3( 5, 0, 0 ), FacingUp, new Vector2( 400, 200 ) ) );
		r.AddTriangles( "plane", ground );
		var body = Box( world, Vector3.Up * 50 );
		Steps( world, 60 );
		r.Add( "landed", body );
		Assert.AreEqual( 10, body.Position.z, 0.5f );

		ground.UpdatePlane( Vector3.Down * 100, FacingUp, new Vector2( 100, 300 ) );
		r.AddTriangles( "moved plane", ground );
		body.Sleeping = false;
		Steps( world, 90 );
		r.Add( "fell", body );
		Assert.AreEqual( -90, body.Position.z, 0.5f );
	} );

	[TestMethod]
	public void ShapeUpdatesMatchNative() => Compare( ( world, r ) =>
	{
		AddGround( world );

		var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = Vector3.Up * 30 };
		var sphere = SetMaterial( body.AddSphereShape( Vector3.Zero, 10 ) );
		sphere._shape.UpdateSphereShape( Vector3.Up * 3, 6 );
		r.Add( "sphere", body );
		r.Add( "sphere shape", sphere.Sphere.Center );
		r.Add( "sphere radius", sphere.Sphere.Radius );

		var capsuleBody = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = new Vector3( 60, 0, 30 ) };
		var capsule = SetMaterial( capsuleBody.AddCapsuleShape( Vector3.Down * 5, Vector3.Up * 5, 4 ) );
		capsule._shape.UpdateCapsuleShape( Vector3.Left * 8, Vector3.Right * 8, 5 );
		r.Add( "capsule", capsuleBody );
		r.Add( "capsule end", capsule.Capsule.CenterB );

		var box = Box( world, new Vector3( -60, 0, 30 ) );
		var boxShape = box.Shapes.Single();
		boxShape._shape.UpdateBoxShape( Vector3.Forward, Quarter, new Vector3( 4, 8, 12 ) );
		r.Add( "box", box );
		r.AddTriangles( "box shape", boxShape );

		Vector3[] points = [new( -9, -9, 0 ), new( 9, -9, 0 ), new( 0, 12, 0 ), new( 0, 0, 14 )];
		boxShape.UpdateHull( Vector3.Zero, Rotation.Identity, points );
		r.Add( "hull", box );
		r.AddTriangles( "hull shape", boxShape );

		Steps( world, 90 );
		r.Add( "sphere landed", body );
		r.Add( "capsule landed", capsuleBody );
		r.Add( "hull landed", box );
	}, 0.01f );

	[TestMethod]
	public void MeshUpdatesMatchNative() => Compare( ( world, r ) =>
	{
		Vector3[] vertices = [new( -100, -100, 0 ), new( 100, -100, 0 ), new( 100, 100, 0 ), new( -100, 100, 0 )];
		int[] indices = [0, 1, 2, 2, 3, 0];
		var mesh = SetMaterial( world.Body.AddMeshShape( vertices.AsSpan(), indices ) );
		r.AddTriangles( "mesh", mesh );
		r.Add( "down", world.Trace.Ray( Vector3.Up * 100, Vector3.Down * 100 ).Run() );

		for ( int i = 0; i < vertices.Length; i++ ) vertices[i] += new Vector3( 10, 0, 25 );
		mesh.UpdateMesh( vertices.AsSpan(), indices );
		r.AddTriangles( "moved", mesh );
		r.Add( "down again", world.Trace.Ray( Vector3.Up * 100, Vector3.Down * 100 ).Run() );
	} );

	[TestMethod]
	public void HeightFieldsMatchNative() => Compare( ( world, r ) =>
	{
		const int sizeX = 24, sizeY = 17;
		var heights = new ushort[sizeX * sizeY];
		var materials = new byte[sizeX * sizeY];
		for ( int x = 0; x < sizeX; x++ )
		{
			for ( int y = 0; y < sizeY; y++ )
			{
				heights[x * sizeY + y] = (ushort)(1000 + x * 150 + y * 90 + x * y % 7 * 60);
				materials[x * sizeY + y] = (byte)(x % 5 == 0 && y % 4 == 0 ? 255 : 0);
			}
		}

		var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static, Position = new Vector3( 10, 20, 5 ) };
		var shape = body.AddHeightFieldShape( heights, materials, sizeX, sizeY, 20, 0.02f );
		SetMaterial( shape );

		void Trace( string name )
		{
			var random = new Random( 4 );
			for ( int i = 0; i < 100; i++ )
			{
				var from = new Vector3( random.Float( -20, 520 ), random.Float( -20, 380 ), 300 );
				var to = from + new Vector3( random.Float( -80, 80 ), random.Float( -80, 80 ), -400 );
				r.Add( $"{name} ray {i}", world.Trace.Ray( from, to ).Run() );
				r.Add( $"{name} sphere {i}", world.Trace.Sphere( 5, from, to ).Run() );
			}
		}

		Trace( "new" );

		// A raised corner with a hole in it, in the same layout
		const int w = 6, h = 4;
		var raised = new ushort[sizeX * sizeY];
		Array.Fill( raised, (ushort)6000 );
		var filled = new byte[sizeX * sizeY];
		filled[1] = 255;
		unsafe
		{
			fixed ( ushort* p = raised )
			fixed ( byte* m = filled )
				shape._shape.UpdateHeightShape( (IntPtr)p, (IntPtr)m, 3, 2, w, h, 20, 0.02f );
		}
		Trace( "updated" );

		var ball = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = new Vector3( 300, 200, 200 ) };
		SetMaterial( ball.AddSphereShape( Vector3.Zero, 8 ) );
		Steps( world, 60 );
		r.Add( "ball", ball );
	}, 0.01f );

	/// <summary>
	/// A baked height field is the same as native's, and can be edited like any other.
	/// </summary>
	[TestMethod]
	public void BakedHeightFieldsMatchNative()
	{
		const int size = 24;
		var heights = new ushort[size * size];
		var materials = new byte[size * size];
		for ( int i = 0; i < heights.Length; i++ )
		{
			heights[i] = (ushort)(i * 7919 % 50000);
			materials[i] = (byte)(i % 31 == 0 ? 255 : i % 2);
		}

		using var first = new TestSurface( false, "box3d_test_first" );
		using var second = new TestSurface( false, "box3d_test_second" );
		int[] surfaces = [first.Index, second.Index];
		var directory = System.IO.Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", "box3d_tests" );
		System.IO.Directory.CreateDirectory( directory );
		try
		{
			var recording = new PhysicsRecording();
			byte[] baked = null;
			recording.Run( ( world, r ) =>
			{
				var shape = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static }.AddHeightFieldShape( heights, materials, size, size, 20, 0.002f, 2, surfaces );
				baked = Sandbox.Resources.VPhysWriter.WriteHeightField( shape._shape );
				r.Add( "bytes", Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( baked ) ) );
			} );

			var name = $"{Guid.NewGuid():N}.vphys";
			System.IO.File.WriteAllBytes( System.IO.Path.Combine( directory, name + "_c" ), baked );
			var physics = PhysicsGroupDescription.Load( $"box3d_tests/{name}" );
			Assert.IsNotNull( physics );

			recording.Run( ( world, r ) =>
			{
				var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static };
				Assert.IsNull( body._body.AddHeightFieldShape( physics, size + 1, 20, 0.002f, surfaces ) );
				Assert.IsNull( body._body.AddHeightFieldShape( physics, size, 21, 0.002f, surfaces ) );
				Assert.IsNull( new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic }._body.AddHeightFieldShape( physics, size, 20, 0.002f, surfaces ) );

				var shape = body._body.AddHeightFieldShape( physics, size, 20, 0.002f, surfaces );
				Assert.IsTrue( shape.IsHeightfieldShape );

				void Trace( string name )
				{
					r.AddTriangles( name, shape );
					var random = new Random( 4 );
					for ( int i = 0; i < 100; i++ )
					{
						var from = new Vector3( random.Float( 0, 460 ), 400, random.Float( 0, 460 ) );
						var hit = world.Trace.Ray( from, from + new Vector3( random.Float( -50, 50 ), -800, random.Float( -50, 50 ) ) ).Run();
						r.Add( $"{name} {i}", hit );
						r.Add( $"{name} {i} surface", !hit.Hit ? 0 : hit.Surface == first ? 1 : hit.Surface == second ? 2 : 0 );
					}
				}

				Trace( "baked" );

				ushort[] raised = new ushort[heights.Length];
				Array.Fill( raised, (ushort)60000 );
				unsafe
				{
					fixed ( ushort* h = raised )
						shape._shape.UpdateHeightShape( (nint)h, 0, 4, 6, 8, 5, 20, 0.002f );
				}
				Trace( "edited" );
			} );
			recording.Check();
		}
		finally
		{
			System.IO.Directory.Delete( directory, true );
		}
	}

	/// <summary>
	/// Points that don't make a hull leave a tiny sphere and say so.
	/// </summary>
	[TestMethod]
	public void FlatHullsWarnLikeNative() => Compare( ( world, r ) =>
	{
		var warnings = 0;
		void OnMessage( LogEvent e )
		{
			if ( e.Message.Contains( "Unable to create hull shape" ) ) warnings++;
		}

		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;
		try
		{
			var body = new PhysicsBody( world );
			var shape = body.AddHullShape( default, Rotation.Identity, new List<Vector3> { new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 ) } );
			r.Add( "flat", shape.IsValid() && shape.IsSphereShape );
			r.Add( "shapes", body.ShapeCount );
			r.Add( "warnings", warnings );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}
		Assert.AreEqual( 1, warnings );
	} );

	/// <summary>
	/// Compiled hulls and meshes, used as they are or rebuilt when they're moved or stretched.
	/// </summary>
	[TestMethod]
	public void ModelShapesMatchNative()
	{
		const int size = 12;
		var vertices = new List<Vector3>();
		var indices = new List<uint>();
		var materials = new List<byte>();
		for ( int y = 0; y <= size; y++ )
		{
			for ( int x = 0; x <= size; x++ )
				vertices.Add( new Vector3( (x - size / 2) * 30, (y - size / 2) * 30, MathF.Sin( x * 0.7f ) * MathF.Cos( y * 0.5f ) * 25 ) );
		}
		for ( int y = 0; y < size; y++ )
		{
			for ( int x = 0; x < size; x++ )
			{
				var i = (uint)(y * (size + 1) + x);
				indices.AddRange( [i, i + 1, i + size + 2, i + size + 2, i + size + 1, i] );
				materials.AddRange( [(byte)(x % 2), (byte)(y % 2)] );
			}
		}

		var random = new Random( 8 );
		var points = new Vector3[24];
		for ( int i = 0; i < points.Length; i++ )
			points[i] = new Vector3( random.Float( -1, 1 ), random.Float( -1, 1 ), random.Float( -1, 1 ) ).Normal * 12 + new Vector3( 3, 0, 0 );

		using var first = new TestSurface( false );
		using var second = new TestSurface( false );
		var physics = PhysicsGroupDescription.Create( $"box3d_tests/{Guid.NewGuid():N}.vphys",
			[new PhysicsBodyBuilder().AddHull( points ).AddMesh( vertices.ToArray(), indices.ToArray(), materials.ToArray() )], [first, second] );
		var part = physics.Parts[0];
		Surface[] surfaces = [first, second, first];
		Assert.AreEqual( surfaces.Length, part.Meshes[0].Surfaces.Length );

		Transform[] transforms =
		[
			Transform.Zero,
			new( 0, Rotation.Identity, 1.75f ),
			new Transform( 0 ) { Scale = new Vector3( 1, 0.5f, 2 ) },
			new Transform( 0 ) { Scale = new Vector3( -1, 1, 1 ) },
			new( new Vector3( 5, 10, 15 ), Rotation.From( 10, 70, 15 ) ),
			new( new Vector3( 5, 10, 15 ), Rotation.From( 10, 70, 15 ), new Vector3( 1, -2, 1 ) )
		];

		var recording = new PhysicsRecording();
		for ( int t = 0; t < transforms.Length; t++ )
		{
			var transform = transforms[t];
			recording.Run( ( world, r ) =>
			{
				var ground = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static };
				PhysicsShape mesh;
				using ( ground._body.UseShapeSurface( first, surfaces ) )
					mesh = ground.AddShape( part.Meshes[0], transform, false );
				r.AddTriangles( $"mesh {t}", mesh );

				var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = Vector3.Up * 120 };
				var hull = body.AddShape( part.Hulls[0], transform );
				SetMaterial( hull );
				Assert.IsTrue( hull.IsHullShape );
				r.AddTriangles( $"hull {t}", hull );
				r.Add( $"body {t}", body );
				r.Add( $"converted {t}", new PhysicsBody( world ) { Position = Vector3.Up * 900 }.AddShape( part.Meshes[0], transform, true ).IsHullShape );

				var random = new Random( 9 );
				var hits = 0;
				for ( int i = 0; i < 60; i++ )
				{
					var from = new Vector3( random.Float( -200, 200 ), random.Float( -200, 200 ), 400 );
					var to = new Vector3( random.Float( -200, 200 ), random.Float( -200, 200 ), -400 );
					if ( i % 2 == 1 ) (from, to) = (to, from);
					var hit = world.Trace.Ray( from, to ).Run();
					r.Add( $"ray {t} {i}", hit );
					r.Add( $"triangle {t} {i}", hit.Triangle );
					// Only the mesh has surfaces
					var isSecond = hit.Shape == mesh && hit.Surface == second;
					if ( hit.Hit ) r.Add( $"surface {t} {i}", isSecond );
					if ( isSecond ) hits++;
				}
				Assert.IsTrue( hits > 0 );

				Steps( world, 60 );
				r.Add( $"landed {t}", body );
			} );
		}
		recording.Check( 0.005f );
	}

	[TestMethod]
	public void LocksAndForcesMatchNative() => Compare( ( world, r ) =>
	{
		world.Gravity = Vector3.Down * 100;
		var locked = Box( world, Vector3.Zero );
		locked.Locking = new PhysicsLock { X = true, Pitch = true, Yaw = true };
		locked.ApplyImpulseAt( new Vector3( 5, 5, 5 ), new Vector3( 900000, 200000, 100000 ) );
		Steps( world, 20 );
		r.Add( "locked", locked );

		var pushed = Box( world, Vector3.Right * 200 );
		pushed.ApplyForce( new Vector3( 1e7f, 0, 0 ) );
		pushed.ApplyTorque( new Vector3( 0, 0, 1e8f ) );
		Steps( world, 5 );
		r.Add( "pushed", pushed );
		pushed.ApplyForce( new Vector3( 1e7f, 0, 0 ) );
		pushed.ApplyTorque( new Vector3( 0, 0, 1e8f ) );
		pushed.ClearForces();
		pushed.ClearTorque();
		Steps( world, 5 );
		r.Add( "cleared", pushed );
		r.Add( "point velocity", pushed.GetVelocityAtPoint( pushed.Position + Vector3.Up * 10 ) );

		var heavy = Box( world, Vector3.Right * 400 );
		heavy.SetInertiaTensor( new Vector3( 5000, 9000, 20000 ), Rotation.Identity );
		heavy.ApplyAngularImpulse( new Vector3( 1e5f, 2e5f, 3e5f ) );
		Steps( world, 5 );
		r.Add( "inertia set", heavy );
		heavy.ResetInertiaTensor();
		r.Add( "inertia reset", heavy );
		heavy.Mass = 70;
		r.Add( "mass set", heavy );
	} );

	[TestMethod]
	public void BuoyancyMatchesNative() => Compare( ( world, r ) =>
	{
		var bodies = new List<PhysicsBody> { Box( world, new Vector3( 0, 0, 4 ) ) };
		var tilted = Box( world, new Vector3( 100, 0, -3 ) );
		tilted.Rotation = Quarter;
		bodies.Add( tilted );

		var sphere = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = new Vector3( 200, 0, 2 ) };
		sphere.AddSphereShape( Vector3.Zero, 12 );
		bodies.Add( sphere );

		var capsule = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = new Vector3( 300, 0, 1 ) };
		capsule.AddCapsuleShape( Vector3.Left * 10, Vector3.Right * 10, 6 );
		bodies.Add( capsule );

		for ( int i = 0; i < 30; i++ )
		{
			foreach ( var body in bodies )
				body._body.ApplyBuoyancy( new Plane( Vector3.Zero, Vector3.Up ), 1000, 0.5f, 0.5f, new Vector3( 20, 5, 0 ), world.Gravity, 1 / 60f );
			Steps( world, 1 );
		}

		for ( int i = 0; i < bodies.Count; i++ ) r.Add( $"floating {i}", bodies[i] );
	}, 0.01f );

	[TestMethod]
	public void OverlapsMatchNative() => Compare( ( world, r ) =>
	{
		PhysicsBody Create( int kind, Vector3 position )
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Keyframed, Position = position };
			switch ( kind )
			{
				case 0: body.AddSphereShape( Vector3.Zero, 10 ); break;
				case 1: body.AddCapsuleShape( Vector3.Down * 8, Vector3.Up * 8, 6 ); break;
				default: body.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 9, 7, 8 ) ); break;
			}
			return body;
		}

		var random = new Random( 5 );
		for ( int a = 0; a < 3; a++ )
		{
			for ( int b = 0; b < 3; b++ )
			{
				for ( int i = 0; i < 12; i++ )
				{
					var self = Create( a, default );
					var other = Create( b, new Vector3( random.Float( 2, 18 ), random.Float( -8, 8 ), random.Float( -8, 8 ) ) );
					var name = $"{a} {b} {i}";
					var touching = self.ComputePenetration( other, out var direction, out var distance );
					r.Add( name + " penetrates", touching ? 1 : 0, direction.x, direction.y, direction.z, distance );
					r.Add( name + " overlaps", self.CheckOverlap( other ) ? 1 : 0, self.CheckOverlap( other, new Transform( new Vector3( 15, 0, 0 ), Quarter ) ) ? 1 : 0 );
					r.Add( name + " closest", self.FindClosestPoint( new Vector3( 40, 30, 20 ) ) );
					self.Remove();
					other.Remove();
				}
			}
		}
	}, 0.005f );

	[TestMethod]
	public void QueriesMatchNative() => Compare( ( world, r ) =>
	{
		var bodies = Box3dWorldTests.Populate( world, 200 );
		for ( int i = 0; i < bodies.Length; i += 9 ) bodies[i].Shapes.First().IsTrigger = true;
		world.Step( 1 / 60f );

		var random = new Random( 6 );
		var found = new PhysicsBody[256];
		for ( int i = 0; i < 200; i++ )
		{
			var center = new Vector3( random.Float( -600, 600 ), random.Float( -300, 300 ), random.Float( 40, 110 ) );
			var count = world._world.FindBodiesInPhysics( center, random.Float( 5, 120 ), found );
			r.Add( $"found {i}", string.Join( ' ', found.Take( count ).Select( x => Array.IndexOf( bodies, x ) ).Order() ) );
		}
	} );

	[TestMethod]
	public void BodyTracesMatchNative() => Compare( ( world, r ) =>
	{
		Box3dWorldTests.Populate( world, 200 );
		var swept = Box( world, Vector3.Up * 400, 6 );
		swept.AddSphereShape( Vector3.Up * 12, 5 );
		swept.AddCapsuleShape( Vector3.Zero, Vector3.Left * 15, 3 );

		var random = new Random( 7 );
		for ( int i = 0; i < 100; i++ )
		{
			var from = new Vector3( random.Float( -600, 600 ), random.Float( -300, 300 ), 300 );
			var to = new Vector3( random.Float( -600, 600 ), random.Float( -300, 300 ), -50 );
			r.Add( $"body {i}", world.Trace.Body( swept, new Transform( from ), to ).Run() );
			r.Add( $"sweep {i}", world.Trace.Sweep( swept, new Transform( from ), new Transform( to ) ).Run() );
			r.Add( $"cone {i}", world.Trace.Cone( 20, 8, from, to ).Run() );
		}

		// It doesn't hit itself
		r.Add( "in place", world.Trace.Body( swept, swept.Transform, swept.Position + Vector3.Up * 100 ).Run() );
	}, 0.005f );

	[TestMethod]
	public void TracesAgainstOneShapeMatchNative() => Compare( ( world, r ) =>
	{
		var random = new Random( 11 );
		Vector3 Point( float size ) => new( random.Float( -size, size ), random.Float( -size, size ), random.Float( -size, size ) );

		for ( int i = 0; i < 25; i++ )
		{
			var (from, to) = (Point( 60 ), Point( 25 ));
			var transform = new Transform( Point( 5 ), i % 3 == 0 ? Rotation.Identity : Quarter );
			PhysicsTraceBuilder[] traces =
			[
				world.Trace.Ray( from, to ),
				world.Trace.Sphere( 4, from, to ),
				world.Trace.Box( new BBox( new Vector3( -3, -4, 0 ), new Vector3( 5, 6, 9 ) ), from, to ),
				world.Trace.Box( new BBox( new Vector3( -3, -4, 0 ), new Vector3( 5, 6, 9 ) ), from, to ).Rotated( Quarter ),
				world.Trace.Capsule( new Capsule( Vector3.Zero, Vector3.Up * 12, 3 ), from, to ),
				world.Trace.Cylinder( 10, 4, from, to )
			];

			for ( int t = 0; t < traces.Length; t++ )
			{
				r.Add( $"{t} against capsule {i}", traces[t].RunAgainstCapsule( new Capsule( new Vector3( -8, 0, 2 ), new Vector3( 10, 3, 0 ), 5 ), transform ) );
				r.Add( $"{t} against sphere {i}", traces[t].RunAgainstSphere( new Sphere( new Vector3( 2, 3, 4 ), 9 ), transform ) );
				r.Add( $"{t} against box {i}", traces[t].RunAgainstBBox( new BBox( new Vector3( -10, -6, -4 ), new Vector3( 8, 7, 6 ) ), transform ) );
			}
		}
	}, 0.005f );

	[TestMethod]
	public void TerrainRaysMatchNative()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var storage = new TerrainStorage();
		storage.SetResolution( 64 );
		(storage.TerrainSize, storage.TerrainHeight) = (1280, 400);
		for ( int i = 0; i < storage.HeightMap.Length; i++ )
			storage.HeightMap[i] = (ushort)(i * 7919 % 9000 + i / 64 * 300);

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 10, 20, 30 );
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		var random = new Random( 12 );
		var recording = new PhysicsRecording();
		for ( int i = 0; i < 100; i++ )
		{
			var from = new Vector3( random.Float( -50, 1350 ), random.Float( -50, 1350 ), 600 );
			var to = new Vector3( random.Float( 0, 1300 ), random.Float( 0, 1300 ), 30 );
			var hit = terrain.RayIntersects( new Ray( from, (to - from).Normal ), 2000, out var position, out var normal, out var fraction );
			recording.Add( $"ray {i}", hit ? 1 : 0, position.x, position.y, position.z, normal.x, normal.y, normal.z, fraction );
		}
		recording.Check();
		scene.Destroy();
	}

	/// <summary>
	/// Another thread may be using the world, so it takes the change when it next steps.
	/// </summary>
	[TestMethod]
	public void EditedSurfaceWaitsForWorldsOnOtherThreads()
	{
		using var surface = new TestSurface( false );
		surface.Density = 1000;
		surface.Reload();

		var world = new PhysicsWorld( PhysicsWorldInternal.Create3d( false, true ) );
		try
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic };
			body.AddBoxShape( BBox.FromPositionAndSize( 0, 20 ), Rotation.Identity ).Surface = surface;
			var mass = body.Mass;

			surface.Density = 2000;
			surface.Reload();
			surface.Reload();
			Assert.AreEqual( mass, body.Mass );

			world.Step( 1 / 60f );
			Assert.AreEqual( mass * 2, body.Mass, mass * 0.001f );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void EditedSurfaceUpdatesItsShapes()
	{
		using var surface = new TestSurface( false );
		using var other = new TestSurface( false );
		surface.Density = 1000;
		surface.Friction = other.Friction = 0.2f;
		surface.Reload();
		other.Reload();

		var world = Box3dWorldTests.CreateWorld();
		try
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic };
			var box = body.AddBoxShape( BBox.FromPositionAndSize( 0, 20 ), Rotation.Identity );
			box.Surface = surface;
			var mass = body.Mass;

			var heights = new ushort[9];
			var ground = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static }
				.AddHeightFieldShape( heights, [0, 1, 0, 1, 0, 1, 0, 1, 0], 3, 3, 20, 1, 2, [surface.Index, other.Index] );

			surface.Density = 2000;
			surface.Friction = 0.7f;
			surface.Reload();

			Assert.AreEqual( mass * 2, body.Mass, mass * 0.001f );

			var id = ((Box3dShape)ground._shape).Id;
			Assert.AreEqual( 0.7f, Box3d.b3Shape_GetMeshSurfaceMaterial( id, 0 ).friction, 0.0001f );
			Assert.AreEqual( 0.2f, Box3d.b3Shape_GetMeshSurfaceMaterial( id, 1 ).friction, 0.0001f );
		}
		finally
		{
			world.Delete();
		}
	}

	sealed class TestSurface : Surface, IDisposable
	{
		public TestSurface( bool scrapes, string name = null )
		{
			RegisterWeakResourceId( $"surfaces/{name ?? $"{Guid.NewGuid():N}"}.surface" );
			if ( scrapes ) SoundCollection = new() { ScrapeRough = new SoundEvent() };
			PostLoad();
		}

		public void Reload() => PostReload();

		public void Dispose()
		{
			UnregisterSurface();
			Game.Resources.Unregister( this );
		}
	}

	[TestMethod]
	public void ScrapesMatchNative()
	{
		using var surface = new TestSurface( true );
		using var silent = new TestSurface( false );
		Compare( ( world, r ) =>
		{
			AddGround( world );
			var total = 0;
			var bodies = new List<PhysicsBody>();
			for ( int i = 0; i < 4; i++ )
			{
				var body = Box( world, new Vector3( 0, i * 40, 10 ) );
				body.Shapes.First().Surface = i == 2 ? silent : surface;
				SetMaterial( body.Shapes.First() );
				body.Shapes.First().SurfaceVelocity = new Vector3( i, 0, 0 );
				bodies.Add( body );
			}

			Steps( world, 10 );
			foreach ( var body in bodies ) body.Velocity = new Vector3( 400, 0, 0 );
			Steps( world, 3 );

			Span<ScrapeContact> contacts = stackalloc ScrapeContact[8];
			foreach ( var body in bodies )
			{
				var count = body._body.GetScrapeContacts( contacts );
				total += count;
				r.Add( "scrapes", count );
				for ( int i = 0; i < count; i++ )
				{
					r.Add( "scrape point", contacts[i].Point );
					r.Add( "scrape normal", contacts[i].Normal );
					r.Add( "scrape force", contacts[i].FrictionForce );
					r.Add( "scrape velocity", contacts[i].SurfaceVelocity );
					r.Add( "scrape ground", body._body.GetScrapeBody( contacts[i] ) == world.Body );
					Assert.AreEqual( surface.Index, contacts[i].SelfSurfaceIndex );
				}
			}
			Assert.IsNull( bodies[0]._body.GetScrapeBody( new ScrapeContact { OtherBodyIndex = -1 } ) );
			Assert.IsTrue( total >= 3, $"Only {total} contacts are scraping" );
		} );
	}

	[TestMethod]
	public void TriggersMatchNative() => Compare( ( world, r ) =>
	{
		AddGround( world );
		var trigger = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static, Position = Vector3.Up * 60 };
		var shape = trigger.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 50, 50, 10 ) );
		shape.IsTrigger = true;

		var bodies = new[] { Box( world, Vector3.Up * 120 ), Box( world, new Vector3( 30, 0, 160 ) ), Box( world, new Vector3( 200, 0, 90 ) ) };
		var step = 0;
		var events = new List<(int Step, bool Start, int Self, int Other)>();
		void Add( bool start, PhysicsBody a, PhysicsBody b )
		{
			if ( a == trigger || b == trigger ) events.Add( (step, start, Array.IndexOf( bodies, a ), Array.IndexOf( bodies, b )) );
		}

		world._world.OnIntersectionStart = c => Add( true, c.Self.Body, c.Other.Body );
		world._world.OnIntersectionEnd = c => Add( false, c.Self.Body, c.Other.Body );

		for ( ; step < 80; step++ )
		{
			world.Step( 1 / 60f );
			for ( int i = 0; i < bodies.Length; i++ )
				r.Add( $"touching {step} {i}", trigger._body.IsTouching( bodies[i], true ) );
		}

		r.Add( "had events", events.Count );
		foreach ( var e in events.Order() )
			r.Add( "event", e.Step, e.Start ? 1 : 0, e.Self, e.Other );
		Assert.IsTrue( events.Count >= 4 );

		// Something already inside
		shape.IsTrigger = false;
		shape.IsTrigger = true;
		trigger.Position = Vector3.Up * 10;
		world.Step( 1 / 60f );
		world.Step( 1 / 60f );
		for ( int i = 0; i < bodies.Length; i++ )
			r.Add( $"touching after {i}", trigger._body.IsTouching( bodies[i], true ) );
	} );
}
