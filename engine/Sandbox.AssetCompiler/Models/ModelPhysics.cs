using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Physics;
using Sandbox.AssetCompiler.Sources;
using Sandbox.ConvexHulls;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Reads the physics nodes of a document into its model's <see cref="ModelContents.Physics"/>.</summary>
static class ModelPhysics
{
	/// <summary>
	/// Reads them all. Shapes can be of what's drawn, so that and the bones are there already, as they are without the
	/// document's modifiers: those change the physics too.
	/// </summary>
	public static void Read( ModelContents model, ModelFiles files )
	{
		var physics = model.Physics;
		foreach ( var bone in model.Bones.All ) physics.Bones[bone.Name] = bone.World;

		var drawn = new Lazy<PhysicsGeometry[]>( () => [.. Drawn( model, "Hull" )] );
		foreach ( var (_, shape) in files.Make( model.Document.In( "PhysicsShapeList", "BasePhysicsShape" ).ToArray(), x => Shape( x, model, files, drawn ) ) ) physics.Shapes.Add( shape );
		foreach ( var node in model.Document.In( "PhysicsJointList", "BasePhysicsJoint" ) )
		{
			if ( Joint( node ) is { } joint ) physics.Joints.Add( joint );
		}
		foreach ( var node in model.Document.In( "PhysicsBodyMarkupList", "PhysicsBodyMarkup" ) ) physics.Bodies.Add( Body( node ) );
	}

	static PhysicsShape Shape( ModelNode node, ModelContents model, ModelFiles files, Lazy<PhysicsGeometry[]> drawn )
	{
		var data = node.Data;

		// Ones from before these had their mesh in the document have nothing
		if ( node.Kind == "PhysicsShapeMesh" && !data.Has( "mesh" ) ) return null;
		PhysicsShape shape = node.Kind switch
		{
			"PhysicsShapeSphere" => new PhysicsSphere( data.GetVector3( "center" ), data.GetFloat( "radius", 10 ) ),
			"PhysicsShapeCapsule" => new PhysicsCapsule( data.GetVector3( "point0" ), data.GetVector3( "point1", new( 2, 0, 0 ) ), data.GetFloat( "radius", 1 ) ),
			"PhysicsShapeCylinder" => new PhysicsCylinder( data.GetVector3( "point0" ), data.GetVector3( "point1", new( 2, 0, 0 ) ), data.GetFloat( "radius", 1 ) ),
			"PhysicsShapeBox" => new PhysicsBox( data.GetVector3( "origin" ), data.GetAngles( "angles" ), data.GetVector3( "dimensions", new( 10 ) ) ),
			"PhysicsShapeHull" => new PhysicsHull( [.. data.GetArray( "hull_vertices" ).Select( x => x.AsVector3() )] ) { Placement = Placement( data ) },
			"PhysicsShapeMesh" => new PhysicsMesh( [PhysicsGeometry.From( PrimitiveMeshes.Read( data.Get( "mesh" ) ), Transform.Zero )] ) { Placement = Placement( data ) },
			"PhysicsHullFromRender" => new PhysicsHulls( drawn.Value )
			{
				Pieces = Pieces( data.GetString( "hull_mode" ) ),
				Options = new() { Simplification = HullSimplification.MergeFaces, FaceMergeAngle = data.GetFloat( "faceMergeAngle", 20 ), MaxVertices = data.GetInt( "maxHullVertices", 32 ) },
			},
			"PhysicsHullFile" => new PhysicsHulls( FileMeshes( node, model, files ) )
			{
				Pieces = Pieces( data.GetString( "import_mode" ) ),
				Placement = Placement( data ),
				Options = new() { Simplification = Simplification( data.GetString( "optimization_algorithm", "QEM" ) ), FaceMergeAngle = data.GetFloat( "faceMergeAngle", 10 ), MaxVertices = data.GetInt( "maxHullVertices" ) },
			},
			"PhysicsMeshFile" => new PhysicsMesh( FileMeshes( node, model, files ) ) { Placement = Placement( data ), MaxVertices = data.GetInt( "maxMeshVertices" ), MaxError = data.GetFloat( "qemError" ) },
			"PhysicsMeshFromRender" => new PhysicsMesh( [.. Drawn( model, "Mesh" )] ) { Placement = new() { OnBone = true } },
			_ => throw new CompileException( $"There's no physics shape called a {node.Kind}" ),
		};
		return shape with { Bone = data.GetString( "parent_bone" ), Surface = data.GetString( "surface_prop" ), Node = node.ToString() };
	}

	static HullPieces Pieces( string mode ) => mode switch { "HullPerMesh" => HullPieces.Mesh, "HullPerElement" => HullPieces.Element, _ => HullPieces.Single };

	static HullSimplification Simplification( string algorithm ) => algorithm switch
	{
		"QEM" => HullSimplification.Quadric,
		"IVR" => HullSimplification.RemoveVertices,
		"IFR" => HullSimplification.MergeFaces,
		_ => HullSimplification.None,
	};

	static PhysicsPlacement Placement( Kv3Value data )
	{
		return new()
		{
			Scale = data.GetFloat( "import_scale", 1 ),
			Offset = data.GetVector3( "offset_origin" ),
			Rotation = data.GetAngles( "offset_angles" ),
			Align = (Alignment( "x" ), Alignment( "y" ), Alignment( "z" )),
			OnBone = data.GetBool( "recenter_on_parent_bone" ),
		};

		PhysicsAlignment Alignment( string axis ) => data.GetString( $"align_origin_{axis}_type" ) switch
		{
			"BoundsMin" => PhysicsAlignment.Min,
			"BoundsCenter" => PhysicsAlignment.Center,
			"BoundsMax" => PhysicsAlignment.Max,
			_ => PhysicsAlignment.None,
		};
	}

	static PhysicsGeometry[] FileMeshes( ModelNode node, ModelContents model, ModelFiles files )
	{
		var scene = files.Read( node );
		return [.. ModelMesh.Choose( scene, node.Data.Get( "import_filter" ), x => model.Warning( x, node ) ).Select( x => PhysicsGeometry.From( scene, x ) )];
	}

	/// <summary>What's drawn, a mesh for each node. Ones that are meshes themselves say what physics they're for.</summary>
	static IEnumerable<PhysicsGeometry> Drawn( ModelContents model, string use ) => model.Meshes
		.Where( x => x.Value.Mesh.Positions.Length > 0 && (x.Key.Kind != "RenderPrimitiveMesh" || x.Key.Data.GetString( "physics_hint", "All" ) is var hint && (hint == "All" || hint == use)) )
		.OrderBy( x => x.Key.Kind switch { "RenderPrimitiveMesh" => 2, "RenderMeshFile" => 0, _ => 1 } )
		.Select( x => PhysicsGeometry.From( x.Value.Mesh, model.Bones.Find( x.Value.ParentBone )?.World ?? Transform.Zero ) );

	static PhysicsJoint Joint( ModelNode node )
	{
		var data = node.Data;
		(float, float)? Limit( string enable, string min, string max ) => data.GetBool( enable ) ? (data.GetFloat( min ), data.GetFloat( max )) : null;

		var friction = data.GetFloat( "friction" );
		PhysicsJoint joint = node.Kind switch
		{
			"PhysicsJointConical" => new ConicalJoint
			{
				Friction = friction,
				SwingLimit = data.GetBool( "enable_swing_limit" ) ? data.GetFloat( "swing_limit" ) : null,
				SwingOffset = data.GetAngles( "swing_offset_angle" ),
				TwistLimit = Limit( "enable_twist_limit", "min_twist_angle", "max_twist_angle" ),
			},
			"PhysicsJointRevolute" => new RevoluteJoint { Friction = friction, Limit = Limit( "enable_limit", "min_angle", "max_angle" ) },
			"PhysicsJointPrismatic" => new PrismaticJoint { Friction = friction, Limit = Limit( "enable_limit", "min_offset", "max_offset" ) },
			"PhysicsJointSpherical" => new SphericalJoint(),
			"PhysicsJointWeld" => new WeldJoint
			{
				// Spelt wrong since the first one was saved
				LinearFrequency = data.GetFloat( "linear_freqeuncy" ),
				LinearDampingRatio = data.GetFloat( "linear_damping_ratio" ),
				MaxForce = data.GetFloat( "max_force" ),
				AngularFrequency = data.GetFloat( "angular_frequency" ),
				AngularDampingRatio = data.GetFloat( "angular_damping_ratio" ),
				MaxTorque = data.GetFloat( "max_torque" ),
			},
			"PhysicsJointNull" => new NullJoint(),
			_ => null,
		};
		if ( joint is null ) return null;
		return joint with
		{
			Parent = data.GetString( "parent_body" ),
			Child = data.GetString( "child_body" ),
			Anchor = new( data.GetVector3( "anchor_origin" ), data.GetAngles( "anchor_angles" ) ),
			Collides = data.GetBool( "collision_enabled" ),
			LinearStrength = data.GetFloat( "linear_strength" ),
			AngularStrength = data.GetFloat( "angular_strength" ),
			Node = node.ToString(),
		};
	}

	static PhysicsBodySettings Body( ModelNode node ) => new()
	{
		Bone = node.Data.GetString( "target_body" ),
		Mass = node.Data.GetFloat( "mass_override" ),
		InertiaScale = node.Data.GetFloat( "inertia_scale", 1 ),
		LinearDamping = node.Data.GetFloat( "linear_damping" ),
		AngularDamping = node.Data.GetFloat( "angular_damping" ),
		OverrideMassCenter = node.Data.GetBool( "use_mass_center_override" ),
		MassCenter = node.Data.GetVector3( "mass_center_override" ),
		GravityScale = node.Data.GetFloat( "gravity_scale", 1 ),
		Node = node.ToString(),
	};
}
