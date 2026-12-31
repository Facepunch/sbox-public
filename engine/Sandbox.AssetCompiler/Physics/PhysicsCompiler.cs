using Sandbox.ConvexHulls;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>
/// Turns what a model asks for into the physics the engine loads: a model's PHYS block.
/// </summary>
sealed class PhysicsCompiler
{
	/// <summary>Points of a capsule that are closer than this make a sphere, and a cylinder this short is nothing.</summary>
	const float SmallestLength = 0.03125f;

	const int CylinderSides = 16;

	/// <summary>What surfaces weigh when nothing says, in kilograms per cubic inch.</summary>
	const float UsualDensity = 0.015625f;

	const float CubicMetersPerCubicInch = 1.6387064e-5f;

	readonly PhysicsDescription description;
	readonly Action<string, string> warn;
	readonly Action<string, string> fail;
	readonly List<PhysicsBody> bodies = [];
	readonly List<string> surfaces = [];

	PhysicsCompiler( PhysicsDescription description, Action<string, string> warn, Action<string, string> fail )
	{
		this.description = description;
		this.warn = warn;
		this.fail = fail;
	}

	/// <summary>Problems are reported to the compile. A model without shapes has physics as well, with nothing in them.</summary>
	public static CompiledPhysics Compile( PhysicsDescription description, CompileContext context ) => Compile( description, context.Warning, context.Error );

	/// <param name="description">What to make.</param>
	/// <param name="warn">Told of what's left out, and which node it's about.</param>
	/// <param name="fail">Told of what can't be made, and which node it's about.</param>
	public static CompiledPhysics Compile( PhysicsDescription description, Action<string, string> warn, Action<string, string> fail ) =>
		new PhysicsCompiler( description, warn, fail ).Compile();

	CompiledPhysics Compile()
	{
		foreach ( var shape in description.Shapes ) AddShape( shape );
		foreach ( var body in bodies ) body.AddMeshes( message => fail( message, null ) );

		// Friction is by what shapes weigh, not what a body is told to
		var densities = surfaces.Select( x => DensityOf( description, x ) ).ToArray();
		var joints = new List<PhysicsJointFrames>();
		foreach ( var joint in description.Joints )
		{
			if ( FindBodies( joint, out var parent, out var child ) ) joints.Add( new( joint, parent, child, bodies, densities ) );
		}
		foreach ( var settings in description.Bodies ) Apply( settings );
		return new( bodies, joints, surfaces );
	}

	/// <summary>What a surface weighs, in kilograms per cubic inch.</summary>
	internal static float DensityOf( PhysicsDescription description, string surface ) =>
		description.Densities.GetValueOrDefault( surface ) is > 0 and var density ? density * CubicMetersPerCubicInch : UsualDensity;

	void AddShape( PhysicsShape shape )
	{
		var bone = shape.Bone ?? "";
		var bind = Transform.Zero;
		if ( bone.Length > 0 && !description.Bones.TryGetValue( bone, out bind ) )
		{
			warn( $"Physics shape node references unknown bone '{bone}'", shape.Node );
			return;
		}

		var body = FindBody( bone );
		if ( body is null ) bodies.Add( body = new( bone, bind ) );

		var surface = SurfaceOf( shape );
		switch ( shape )
		{
			case PhysicsSphere sphere:
				body.AddSphere( surface, sphere.Center, sphere.Radius );
				break;
			case PhysicsCapsule capsule when capsule.From.DistanceSquared( capsule.To ) < SmallestLength * SmallestLength:
				body.AddSphere( surface, (capsule.From + capsule.To) * 0.5f, capsule.Radius );
				break;
			case PhysicsCapsule capsule:
				body.AddCapsule( surface, capsule.From, capsule.To, capsule.Radius );
				break;
			case PhysicsBox box:
				AddHull( body, surface, Corners( box ), shape );
				break;
			case PhysicsCylinder cylinder:
				AddHull( body, surface, Corners( cylinder ), shape );
				break;
			case PhysicsHull hull:
				AddHull( body, surface, hull.Placement.ToBone( hull.Points, bind, null ), shape );
				break;
			case PhysicsHulls hulls:
				var bounds = PhysicsGeometry.BoundsOf( hulls.Geometry );
				foreach ( var points in HullsAround( hulls ) ) AddHull( body, surface, hulls.Placement.ToBone( points, bind, bounds ), shape );
				break;
			case PhysicsMesh mesh:
				AddMesh( body, surface, mesh, bind );
				break;
			default:
				throw new ArgumentException( $"No such shape: {shape.GetType().Name}" );
		}
	}

	/// <summary>Its place in the list of all of them.</summary>
	int SurfaceOf( PhysicsShape shape )
	{
		var name = string.IsNullOrEmpty( shape.Surface ) ? "default" : shape.Surface;
		var index = surfaces.IndexOf( name );
		if ( index >= 0 ) return index;
		surfaces.Add( name );
		return surfaces.Count - 1;
	}

	void AddHull( PhysicsBody body, int surface, Vector3[] points, PhysicsShape shape )
	{
		var hull = QuickHull.FromPoints( points, 0 );
		if ( points.Length == 0 || !hull.IsValid ) fail( $"Cannot construct hull: {(points.Length == 0 ? "it has no points" : hull.Error)}", shape.Node );
		else if ( CollisionHull.Create( hull.Positions, HullOptions.Exact, out var error ) is { } made ) body.AddHull( surface, made );
		else warn( error, shape.Node );
	}

	/// <summary>The corners of the hulls around geometry, in its own space.</summary>
	List<Vector3[]> HullsAround( PhysicsHulls shape )
	{
		var pieces = shape.Pieces switch
		{
			HullPieces.Mesh => shape.Geometry.Select( x => x.Vertices ),
			HullPieces.Element => shape.Geometry.SelectMany( x => x.Elements() ),
			_ => [[.. shape.Geometry.SelectMany( x => x.Vertices )]],
		};

		// Making them simpler is slow when there's a lot of geometry
		var sources = pieces.ToArray();
		var hulls = new QuickHull[sources.Length];
		Parallel.For( 0, sources.Length, i => hulls[i] = new HullBuilder().Build( sources[i], shape.Options, out _ ) );

		var corners = new List<Vector3[]>();
		foreach ( var hull in hulls )
		{
			if ( hull is null ) continue;
			if ( hull.Exceeds( HullOptions.EngineLimit, HullOptions.EngineLimit, HullOptions.EngineLimit ) ) warn( CollisionHull.TooComplex( hull ), shape.Node );
			else corners.Add( hull.Positions );
		}
		return corners;
	}

	static void AddMesh( PhysicsBody body, int surface, PhysicsMesh mesh, in Transform bind )
	{
		var bounds = PhysicsGeometry.BoundsOf( mesh.Geometry );
		foreach ( var geometry in mesh.Geometry )
		{
			var simplify = mesh.MaxError > 0 || (mesh.MaxVertices > 0 && geometry.Vertices.Length > mesh.MaxVertices);
			foreach ( var (vertices, triangles) in simplify ? geometry.Simplified( mesh.MaxVertices, mesh.MaxError ) : [(geometry.Vertices, geometry.Triangles)] )
			{
				body.AddTriangles( surface, mesh.Placement.ToBone( vertices, bind, bounds ), mesh.Placement.TurnsFaces ? PhysicsGeometry.Turned( triangles ) : triangles );
			}
		}
	}

	static Vector3[] Corners( PhysicsBox box )
	{
		var corners = new Vector3[8];
		for ( var i = 0; i < 8; i++ )
		{
			var corner = box.Size * 0.5f * new Vector3( (i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1 );
			corners[i] = box.Center + box.Rotation * corner;
		}
		return corners;
	}

	static Vector3[] Corners( PhysicsCylinder cylinder )
	{
		var along = cylinder.To - cylinder.From;
		var length = along.Length;
		if ( length < SmallestLength ) return [];

		var (center, rotation) = ((cylinder.From + cylinder.To) * 0.5f, Rotation.From( Vector3.VectorAngle( along ) ));
		var corners = new Vector3[2 * CylinderSides];
		for ( var i = 0; i < CylinderSides; i++ )
		{
			var (y, z) = MathF.SinCos( (i + 1) * MathF.Tau / CylinderSides );
			corners[i * 2] = center + rotation * new Vector3( -length * 0.5f, z * cylinder.Radius, y * cylinder.Radius );
			corners[i * 2 + 1] = center + rotation * new Vector3( length * 0.5f, z * cylinder.Radius, y * cylinder.Radius );
		}
		return corners;
	}

	bool FindBodies( PhysicsJoint joint, out PhysicsBody parent, out PhysicsBody child )
	{
		child = null;
		parent = FindBody( joint.Parent );
		if ( parent is null && joint.Parent != PhysicsJoint.World ) warn( $"Unknown parent physics body '{joint.Parent}'", joint.Node );
		else if ( (child = FindBody( joint.Child )) is null ) warn( $"Unknown child physics body '{joint.Child}'", joint.Node );
		return child is not null;
	}

	void Apply( PhysicsBodySettings settings )
	{
		// One for a bone without shapes changes the body that has no bone
		if ( (FindBody( settings.Bone ) ?? FindBody( "" )) is { } body ) body.Settings = settings;
		else if ( string.IsNullOrEmpty( settings.Bone ) ) warn( "A target body must be specified unless there is also one or more physics shapes without a specified body.", settings.Node );
		else warn( $"Unknown physics body '{settings.Bone}'", settings.Node );
	}

	PhysicsBody FindBody( string bone ) => bodies.Find( x => string.Equals( x.Bone, bone ?? "", StringComparison.OrdinalIgnoreCase ) );
}
