using System.Runtime.InteropServices;
using Borealis.Source2.Resources;
using Sandbox;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Physics;
using Sandbox.ConvexHulls;

namespace TestAssetCompiler;

[TestClass]
public class PhysicsCompilerTest
{
	readonly List<string> warnings = [];
	readonly List<string> errors = [];

	Kv3Value Compile( PhysicsDescription description )
	{
		var physics = PhysicsCompiler.Compile( description, ( message, node ) => warnings.Add( $"{node}: {message}" ), ( message, node ) => errors.Add( $"{node}: {message}" ) );
		return physics.Data;
	}

	/// <summary>Compiles, expecting nothing to be wrong.</summary>
	Kv3Value Build( PhysicsDescription description )
	{
		var data = Compile( description );
		Assert.AreEqual( "", string.Join( "\n", warnings.Concat( errors ) ) );
		return data;
	}

	Kv3Value Build( params PhysicsShape[] shapes )
	{
		var description = new PhysicsDescription();
		description.Shapes.AddRange( shapes );
		return Build( description );
	}

	static PhysicsDescription Limb()
	{
		var description = new PhysicsDescription();
		description.Bones.Add( "upper", new( new( 0, 0, 100 ), Rotation.FromYaw( 90 ) ) );
		description.Bones.Add( "lower", new( new( 0, 20, 100 ), Rotation.FromYaw( 90 ) ) );
		description.Shapes.Add( new PhysicsBox( default, Rotation.Identity, new( 10 ) ) { Bone = "upper" } );
		description.Shapes.Add( new PhysicsBox( default, Rotation.Identity, new( 10 ) ) { Bone = "lower" } );
		return description;
	}

	static IReadOnlyList<Kv3Value> ShapesOf( Kv3Value data, string kind, int part = 0 ) => data.GetArray( "m_parts" )[part].Get( "m_rnShape" ).GetArray( kind );

	static Kv3Value HullOf( Kv3Value data, int hull = 0 ) => ShapesOf( data, "m_hulls" )[hull].Get( "m_Hull" );

	static BBox BoundsOf( Kv3Value hull ) => new( hull.Get( "m_Bounds" ).GetVector3( "m_vMinBounds" ), hull.Get( "m_Bounds" ).GetVector3( "m_vMaxBounds" ) );

	static void AssertNear( Vector3 expected, Vector3 actual ) => Assert.IsTrue( expected.Distance( actual ) < 0.001f, $"{actual} isn't {expected}" );

	static void AssertBounds( Vector3 min, Vector3 max, Kv3Value hull )
	{
		AssertNear( min, BoundsOf( hull ).Mins );
		AssertNear( max, BoundsOf( hull ).Maxs );
	}

	/// <summary>Cubes whose faces are squares, side by side. Each has a group of its own.</summary>
	static PhysicsGeometry Cubes( params float[] at )
	{
		int[] corners = [0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5];
		return new( [.. at.SelectMany( x => Enumerable.Range( 0, 8 ).Select( i => new Vector3( x + (i & 1) * 10, (i >> 1 & 1) * 10, (i >> 2) * 10 ) ) )],
			[.. at.SelectMany( ( _, i ) => corners.Select( x => i * 8 + x ) )] )
		{ Groups = [.. at.SelectMany( ( _, i ) => Enumerable.Repeat( i, 12 ) )] };
	}

	static (Vector3[] Vertices, int[] Triangles) MeshOf( Kv3Value data )
	{
		var written = (Dictionary<string, object>)Kv3.Read( Kv3BinaryWriter.Write( ShapesOf( data, "m_meshes" )[0].Get( "m_Mesh" ), Kv3Format.Generic ) );
		return (MemoryMarshal.Cast<byte, Vector3>( (byte[])written["m_Vertices"] ).ToArray(), MemoryMarshal.Cast<byte, int>( (byte[])written["m_Triangles"] ).ToArray());
	}

	/// <summary>Less than nothing if its triangles face inwards.</summary>
	static float VolumeOf( (Vector3[] Vertices, int[] Triangles) mesh ) => mesh.Triangles.Chunk( 3 ).Sum( x => Vector3.Dot( mesh.Vertices[x[0]], Vector3.Cross( mesh.Vertices[x[1]], mesh.Vertices[x[2]] ) ) ) / 6;

	[TestMethod]
	public void ShapesOnABoneAreOneBody()
	{
		var description = Limb();
		description.Shapes.Add( new PhysicsSphere( new( 1, 2, 3 ), 4 ) { Bone = "UPPER" } );
		description.Shapes.Add( new PhysicsSphere( default, 1 ) );
		var data = Build( description );

		CollectionAssert.AreEqual( new[] { "upper", "lower", "" }, data.GetArray( "m_boneNames" ).Select( x => x.AsString() ).ToArray() );
		CollectionAssert.AreEqual( new[] { "upper", "lower", "" }.Select( x => (long)new StringToken( x ).Value ).ToArray(), data.GetArray( "m_bonesHash" ).Select( x => x.AsInteger() ).ToArray() );
		CollectionAssert.AreEqual( new long[] { 2, 1, 0 }, data.GetArray( "m_indexNames" ).Select( x => x.AsInteger() ).ToArray() );
		Assert.AreEqual( 3, data.GetArray( "m_parts" ).Count );
		Assert.AreEqual( 1, ShapesOf( data, "m_hulls", 0 ).Count );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), ShapesOf( data, "m_spheres", 0 )[0].Get( "m_Sphere" ).GetVector3( "m_vCenter" ) );

		// Rows of a matrix, whose last column is the position
		var pose = data.GetArray( "m_bindPose" )[1].Items().Select( x => (float)x.AsDouble() ).ToArray();
		AssertNear( new( 0, 20, 100 ), new( pose[3], pose[7], pose[11] ) );
		AssertNear( new( 0, 1, 0 ), new( pose[0], pose[4], pose[8] ) );
	}

	[TestMethod]
	public void AModelWithoutBonesHasOneBodyWithoutAName()
	{
		var data = Build( new PhysicsSphere( default, 1 ), new PhysicsSphere( default, 2 ) );
		Assert.AreEqual( 1, data.GetArray( "m_parts" ).Count );
		Assert.AreEqual( 0, data.GetArray( "m_boneNames" ).Count );
		Assert.AreEqual( 0, data.GetArray( "m_bindPose" ).Count );
	}

	[TestMethod]
	public void ModelsWithoutShapesHaveEmptyPhysics()
	{
		var empty = Build( new PhysicsDescription() );
		foreach ( var list in new[] { "m_parts", "m_boneNames", "m_collisionAttributes", "m_surfacePropertyHashes" } ) Assert.AreEqual( 0, empty.GetArray( list ).Count, list );

		var description = Limb();
		description.Bones.Clear();
		description.Shapes[0] = description.Shapes[0] with { Node = "arm" };
		Assert.AreEqual( 0, Compile( description ).GetArray( "m_parts" ).Count );
		Assert.AreEqual( "arm: Physics shape node references unknown bone 'upper'", warnings[0] );
	}

	[TestMethod]
	public void SurfacesAreListedOnce()
	{
		var data = Build( new PhysicsSphere( default, 1 ) { Surface = "wood" }, new PhysicsSphere( default, 1 ) { Surface = "" }, new PhysicsSphere( default, 1 ) { Surface = "wood" } );
		CollectionAssert.AreEqual( new[] { "wood", "default" }.Select( x => (long)new StringToken( x ).Value ).ToArray(), data.GetArray( "m_surfacePropertyHashes" ).Select( x => x.AsInteger() ).ToArray() );
		CollectionAssert.AreEqual( new[] { 0, 1, 0 }, ShapesOf( data, "m_spheres" ).Select( x => x.GetInt( "m_nSurfacePropertyIndex" ) ).ToArray() );
	}

	[TestMethod]
	public void RoundShapes()
	{
		var data = Build( new PhysicsCapsule( default, new( 0, 0, 10 ), 2 ), new PhysicsCapsule( default, new( 0, 0, 0.01f ), 2 ), new PhysicsCylinder( default, new( 0, 0, 10 ), 2 ) );
		Assert.AreEqual( 1, ShapesOf( data, "m_capsules" ).Count );
		Assert.AreEqual( 1, ShapesOf( data, "m_spheres" ).Count );

		var cylinder = HullOf( data );
		Assert.AreEqual( 32, cylinder.GetArray( "m_Vertices" ).Count );
		Assert.AreEqual( 18, cylinder.GetArray( "m_Faces" ).Count );
		AssertBounds( new( -2, -2, 0 ), new( 2, 2, 10 ), cylinder );
	}

	[TestMethod]
	public void BoxesTurnAboutTheirMiddle()
	{
		var data = Build( new PhysicsBox( new( 100, 0, 0 ), Rotation.FromYaw( 90 ), new( 10, 20, 30 ) ) );
		AssertBounds( new( 90, -5, -15 ), new( 110, 5, 15 ), HullOf( data ) );
	}

	[TestMethod]
	public void HullsThatCantBeMadeAreErrors()
	{
		var description = new PhysicsDescription();
		description.Shapes.Add( new PhysicsHull( [] ) { Node = "empty" } );
		description.Shapes.Add( new PhysicsSphere( default, 1 ) );
		Compile( description );
		Assert.AreEqual( "empty: Cannot construct hull: it has no points", errors.Single() );
	}

	[TestMethod]
	public void HullsThatAreTooComplexAreLeftOut()
	{
		var random = new Random( 1 );
		var ball = Enumerable.Range( 0, 1000 ).Select( _ => new Vector3( random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f ).Normal * 100 ).ToArray();
		var description = new PhysicsDescription();
		description.Shapes.Add( new PhysicsHulls( [new( ball, [] )] ) { Options = HullOptions.Exact, Node = "ball" } );
		Assert.AreEqual( 0, ShapesOf( Compile( description ), "m_hulls" ).Count );
		StringAssert.StartsWith( warnings.Single(), "ball: Hull too complex" );

		warnings.Clear();
		description.Shapes[0] = new PhysicsHulls( [new( ball, [] )] );
		Assert.AreEqual( 1, ShapesOf( Build( description ), "m_hulls" ).Count );
	}

	[TestMethod]
	public void GeometryHasAHullForEachPiece()
	{
		PhysicsGeometry[] geometry = [Cubes( 0, 20 ), Cubes( 40 )];
		int Hulls( HullPieces pieces ) => ShapesOf( Build( new PhysicsHulls( geometry ) { Pieces = pieces } ), "m_hulls" ).Count;
		Assert.AreEqual( 1, Hulls( HullPieces.Single ) );
		Assert.AreEqual( 2, Hulls( HullPieces.Mesh ) );
		Assert.AreEqual( 3, Hulls( HullPieces.Element ) );
	}

	[TestMethod]
	public void PointsArePlacedInTheModelAndThenOnTheirBone()
	{
		var description = Limb();
		description.Shapes.Clear();
		var shape = new PhysicsHulls( [Cubes( 5 )] )
		{
			Bone = "lower",
			Placement = new() { Scale = 2, Offset = new( 0, 10, 0 ), Align = (PhysicsAlignment.Min, PhysicsAlignment.Center, PhysicsAlignment.Max) },
		};
		description.Shapes.Add( shape );
		description.Shapes.Add( shape with { Placement = shape.Placement with { OnBone = true } } );
		var data = Build( description );

		// 0 to 20, 10 to 30 and -20 to 0 in the model, where the bone looks along Y from 0, 20, 100
		AssertBounds( new( -10, -20, -120 ), new( 10, 0, -100 ), HullOf( data ) );
		AssertBounds( new( 0, 10, -20 ), new( 20, 30, 0 ), HullOf( data, 1 ) );
	}

	[TestMethod]
	public void MeshesOfABodyBecomeOne()
	{
		var data = Build( new PhysicsMesh( [Cubes( 0 )] ) { Surface = "wood" }, new PhysicsMesh( [Cubes( 20 ), Cubes( 40 )] ) { Surface = "metal" } );
		var mesh = ShapesOf( data, "m_meshes" ).Single().Get( "m_Mesh" );
		CollectionAssert.AreEquivalent( Enumerable.Repeat( 0, 12 ).Concat( Enumerable.Repeat( 1, 24 ) ).ToArray(), mesh.GetArray( "m_Materials" ).Select( x => (int)x.AsInteger() ).ToArray() );
		Assert.AreEqual( 36 * 3, MeshOf( data ).Triangles.Length );
		Assert.AreEqual( 3000, VolumeOf( MeshOf( data ) ), 0.1f );

		// It can't move by itself
		Assert.AreEqual( 2, data.GetArray( "m_parts" )[0].GetInt( "m_nFlags" ) );
		Assert.AreEqual( 0, Build( new PhysicsSphere( default, 1 ) ).GetArray( "m_parts" )[0].GetInt( "m_nFlags" ) );
	}

	[TestMethod]
	public void EachGroupOfABigMeshIsSimplified()
	{
		const int side = 41;
		var vertices = Enumerable.Range( 0, side * side ).Select( i => new Vector3( i % side, i / side, MathF.Sin( i % side * 0.2f ) ) * 10 ).ToArray();
		var cells = Enumerable.Range( 0, side * side ).Where( i => i % side < side - 1 && i / side < side - 1 ).ToArray();
		var ground = new PhysicsGeometry( vertices, [.. cells.SelectMany( i => new[] { i, i + 1, i + side + 1, i, i + side + 1, i + side } )] )
		{
			Groups = [.. cells.SelectMany( i => Enumerable.Repeat( i % side < side / 2 ? 0 : 1, 2 ) )],
		};

		Assert.AreEqual( cells.Length * 2, MeshOf( Build( new PhysicsMesh( [ground] ) ) ).Triangles.Length / 3 );
		Assert.IsTrue( MeshOf( Build( new PhysicsMesh( [ground] ) { MaxVertices = 100 } ) ).Vertices.Length is > 100 and <= 200 );
		Assert.IsTrue( MeshOf( Build( new PhysicsMesh( [ground] ) { MaxError = 1 } ) ).Triangles.Length < cells.Length * 3 );
	}

	[TestMethod]
	public void BodySettingsWithoutABodyGoToTheModels()
	{
		var description = Limb();
		description.Bodies.Add( new() { Bone = "lower", Mass = 5, LinearDamping = 1, AngularDamping = 2, GravityScale = 3, InertiaScale = 4, OverrideMassCenter = true, MassCenter = new( 1, 2, 3 ) } );
		description.Bodies.Add( new() { Bone = "missing", Mass = 7, Node = "markup" } );
		var data = Compile( description );
		Assert.AreEqual( "markup: Unknown physics body 'missing'", warnings.Single() );
		Assert.AreEqual( 0, data.GetArray( "m_parts" )[0].GetFloat( "m_flMass" ) );
		Assert.AreEqual( 1, data.GetArray( "m_parts" )[0].GetFloat( "m_flInertiaScale" ) );
		var lower = data.GetArray( "m_parts" )[1];
		Assert.AreEqual( (5f, 1f, 2f, 3f, 4f), (lower.GetFloat( "m_flMass" ), lower.GetFloat( "m_flLinearDamping" ), lower.GetFloat( "m_flAngularDamping" ), lower.GetFloat( "m_flGravityScale" ), lower.GetFloat( "m_flInertiaScale" )) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), lower.GetVector3( "m_vMassCenterOverride" ) );

		warnings.Clear();
		description.Shapes.Add( new PhysicsSphere( default, 1 ) );
		Assert.AreEqual( 7, Build( description ).GetArray( "m_parts" )[2].GetFloat( "m_flMass" ) );
	}

	static (Vector3 Position, Rotation Rotation) FrameOf( Kv3Value joint, string name )
	{
		var x = joint.GetArray( name ).Select( x => (float)x.AsDouble() ).ToArray();
		return (new( x[0], x[1], x[2] ), new( x[4], x[5], x[6], x[7] ));
	}

	[TestMethod]
	public void JointsAreWhereTheirAnchorIsOnBothBodies()
	{
		var description = Limb();
		description.Joints.Add( new SphericalJoint { Parent = "upper", Child = "lower", Anchor = new( new( 15, 0, 0 ) ), LinearStrength = 6, Collides = true } );
		description.Joints.Add( new NullJoint { Parent = PhysicsJoint.World, Child = "lower", Anchor = new( new( 0, 20, 90 ) ) } );
		var joints = Build( description ).GetArray( "m_joints" );

		Assert.AreEqual( (1, 0, 1, 0), (joints[0].GetInt( "m_nType" ), joints[0].GetInt( "m_nBody1" ), joints[0].GetInt( "m_nBody2" ), joints[0].GetInt( "m_nFlags" )) );
		Assert.IsTrue( joints[0].GetBool( "m_bEnableCollision" ) );
		Assert.AreEqual( 6, joints[0].GetFloat( "m_flLinearStrength" ) );
		AssertNear( new( 15, 0, 0 ), FrameOf( joints[0], "m_Frame1" ).Position );
		AssertNear( new( -5, 0, 0 ), FrameOf( joints[0], "m_Frame2" ).Position );

		// The world's anchor is in the model
		Assert.AreEqual( 1, joints[1].GetInt( "m_nFlags" ) );
		AssertNear( new( 0, 20, 90 ), FrameOf( joints[1], "m_Frame1" ).Position );
		AssertNear( new( 0, 0, -10 ), FrameOf( joints[1], "m_Frame2" ).Position );
	}

	[TestMethod]
	public void HingesStartInTheMiddleOfTheirLimits()
	{
		var description = Limb();
		description.Joints.Add( new RevoluteJoint { Parent = "upper", Child = "lower", Limit = (-10, 50) } );
		description.Joints.Add( new RevoluteJoint { Parent = "upper", Child = "lower" } );
		var joints = Build( description ).GetArray( "m_joints" );

		var limit = joints[0].Get( "m_TwistLimit" );
		Assert.AreEqual( -30, limit.GetFloat( "m_flMin" ).RadianToDegree(), 0.001f );
		Assert.AreEqual( 30, limit.GetFloat( "m_flMax" ).RadianToDegree(), 0.001f );
		Assert.AreEqual( 20, FrameOf( joints[0], "m_Frame1" ).Rotation.Yaw(), 0.001f );
		Assert.IsTrue( joints[0].GetBool( "m_bEnableTwistLimit" ) );
		Assert.IsFalse( joints[1].GetBool( "m_bEnableTwistLimit" ) );
	}

	[TestMethod]
	public void LimitsAndSprings()
	{
		var description = Limb();
		description.Joints.Add( new ConicalJoint { Parent = "upper", Child = "lower", SwingLimit = 45, TwistLimit = (-20, 20) } );
		description.Joints.Add( new PrismaticJoint { Parent = "upper", Child = "lower", Limit = (-3, 4) } );
		description.Joints.Add( new WeldJoint { Parent = "upper", Child = "lower", LinearFrequency = 2, LinearDampingRatio = 0.5f, MaxForce = 9 } );
		var joints = Build( description ).GetArray( "m_joints" );

		Assert.AreEqual( MathF.PI / 4, joints[0].Get( "m_SwingLimit" ).GetFloat( "m_flMax" ), 1e-5f );
		Assert.IsTrue( joints[0].GetBool( "m_bEnableSwingLimit" ) && joints[0].GetBool( "m_bEnableTwistLimit" ) );
		Assert.AreEqual( (-3f, 4f), (joints[1].Get( "m_LinearLimit" ).GetFloat( "m_flMin" ), joints[1].Get( "m_LinearLimit" ).GetFloat( "m_flMax" )) );
		Assert.IsFalse( joints[1].GetBool( "m_bEnableLinearMotor" ) );
		Assert.AreEqual( (2f, 0.5f, 9f), (joints[2].GetFloat( "m_flLinearFrequency" ), joints[2].GetFloat( "m_flLinearDampingRatio" ), joints[2].GetFloat( "m_flMaxForce" )) );
	}

	[TestMethod]
	public void FrictionHoldsUpSomeOfWhatTheChildWeighs()
	{
		var description = Limb();
		description.Shapes[1] = description.Shapes[1] with { Surface = "heavy" };
		description.Densities["heavy"] = 1000;
		description.Joints.Add( new RevoluteJoint { Parent = "upper", Child = "lower", Friction = 0.5f, Anchor = new( new( 10, 0, 0 ) ) } );
		var joint = Build( description ).GetArray( "m_joints" )[0];
		var weight = 1000 * 1.6387064e-5f * 1000 * 360;
		Assert.AreEqual( weight / 2, joint.GetFloat( "m_flMaxForce" ), 0.01f );
		Assert.AreEqual( weight / 2 * 10, joint.GetFloat( "m_flMaxTorque" ), 0.5f );
	}

	[TestMethod]
	public void JointsWithoutTheirBodiesAreLeftOut()
	{
		var description = Limb();
		description.Joints.Add( new WeldJoint { Parent = "missing", Child = "lower", Node = "a" } );
		description.Joints.Add( new WeldJoint { Parent = "upper", Child = "missing", Node = "b" } );
		Assert.AreEqual( 0, Compile( description ).GetArray( "m_joints" ).Count );
		CollectionAssert.AreEqual( new[] { "a: Unknown parent physics body 'missing'", "b: Unknown child physics body 'missing'" }, warnings );
	}

	[TestMethod]
	public void MirroredShapesStayOnTheirBonesAndFaceOutwards()
	{
		var description = Limb();
		description.Shapes.Clear();
		description.Shapes.Add( new PhysicsHulls( [Cubes( 0 )] ) { Bone = "lower" } );
		description.Shapes.Add( new PhysicsMesh( [Cubes( 0 )] ) { Bone = "lower" } );
		description.Shapes.Add( new PhysicsSphere( new( 1, 0, 0 ), 1 ) { Bone = "lower" } );
		description.Resize( new ScaleAndMirror( 2, MirrorY: true ) );
		var data = Build( description );

		var bone = description.Bones["lower"];
		AssertNear( new( 0, -40, 200 ), bone.Position );
		AssertNear( new( 0, -42, 200 ), bone.PointToWorld( ShapesOf( data, "m_spheres" )[0].Get( "m_Sphere" ).GetVector3( "m_vCenter" ) ) );
		Assert.AreEqual( 2, ShapesOf( data, "m_spheres" )[0].Get( "m_Sphere" ).GetFloat( "m_flRadius" ) );

		var corners = HullOf( data ).GetArray( "m_Vertices" ).Select( x => bone.PointToWorld( x.AsVector3() ) ).ToArray();
		var box = BBox.FromPoints( corners );
		AssertNear( new( 0, -20, 0 ), box.Mins );
		AssertNear( new( 20, 0, 20 ), box.Maxs );
		Assert.AreEqual( 8000, VolumeOf( MeshOf( data ) ), 1 );
	}
}
