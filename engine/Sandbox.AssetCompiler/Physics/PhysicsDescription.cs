using System.Numerics;
using Sandbox.ConvexHulls;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>
/// What a model's physics are made of, which is what its nodes ask for once they're read: shapes, the joints between them and
/// changes to the bodies they make. <see cref="PhysicsCompiler"/> turns it into what the engine loads.
/// <para>
/// Every bone with a shape on it is a body, and shapes without a bone share one of their own. Bodies are in the order of their
/// first shapes.
/// </para>
/// <para>
/// The collision tags of nodes aren't here. Compiled models have never had them, so games would collide with things they
/// don't now if they did.
/// </para>
/// </summary>
sealed class PhysicsDescription
{
	/// <summary>
	/// Where the model's bones are in its bind pose, in the model's space and inches. Shapes on bones that aren't here are left
	/// out with a warning.
	/// </summary>
	public Dictionary<string, Transform> Bones { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What surfaces weigh, in kilograms per cubic metre, which only matters to joints with <see cref="FrictionJoint.Friction"/>.
	/// Ones that aren't here weigh about as much as water.
	/// </summary>
	public Dictionary<string, float> Densities { get; } = new( StringComparer.OrdinalIgnoreCase ) { ["default"] = 2000 };

	public List<PhysicsShape> Shapes { get; } = [];

	public List<PhysicsJoint> Joints { get; } = [];

	/// <summary>Changes to bodies, which shapes make. A later one for the same body replaces all of an earlier one.</summary>
	public List<PhysicsBodySettings> Bodies { get; } = [];

	/// <summary>Resizes and mirrors all of it about the model's origin, bones included. Mass centres stay as they're given.</summary>
	public void Resize( in ScaleAndMirror by )
	{
		for ( var i = 0; i < Shapes.Count; i++ ) Shapes[i] = Shapes[i].Resized( by, BoneOf( Shapes[i].Bone ) );
		for ( var i = 0; i < Joints.Count; i++ ) Joints[i] = Joints[i].Resized( by, BoneOf( Joints[i].Parent ) );
		foreach ( var (name, bone) in Bones.ToArray() ) Bones[name] = by.Bone( bone );
	}

	/// <summary>Moves all of it, bones included. What's on a bone goes with that.</summary>
	public void Translate( Vector3 by )
	{
		for ( var i = 0; i < Shapes.Count; i++ ) Shapes[i] = Shapes[i].Moved( by, BoneOf( Shapes[i].Bone ) is not null );
		for ( var i = 0; i < Joints.Count; i++ )
		{
			if ( BoneOf( Joints[i].Parent ) is null ) Joints[i] = Joints[i] with { Anchor = Joints[i].Anchor.Add( by, true ) };
		}
		foreach ( var (name, bone) in Bones.ToArray() ) Bones[name] = bone.Add( by, true );
	}

	/// <summary>Gives bones other names, wherever they're named.</summary>
	/// <param name="newName">What a bone is called now by what it was, or the same.</param>
	public void RenameBones( Func<string, string> newName )
	{
		var bones = Bones.ToArray();
		Bones.Clear();
		foreach ( var (name, bone) in bones ) Bones[newName( name )] = bone;
		for ( var i = 0; i < Shapes.Count; i++ ) Shapes[i] = Shapes[i] with { Bone = newName( Shapes[i].Bone ) };
		for ( var i = 0; i < Joints.Count; i++ ) Joints[i] = Joints[i] with { Parent = newName( Joints[i].Parent ), Child = newName( Joints[i].Child ) };
		for ( var i = 0; i < Bodies.Count; i++ ) Bodies[i] = Bodies[i] with { Bone = newName( Bodies[i].Bone ) };
	}

	Transform? BoneOf( string name ) => !string.IsNullOrEmpty( name ) && Bones.TryGetValue( name, out var bone ) ? bone : null;
}

/// <summary>Something to collide with, or several made from the same thing.</summary>
abstract record PhysicsShape
{
	/// <summary>What it moves with. Empty for the model itself.</summary>
	public string Bone { get; init; } = "";

	/// <summary>The name of the surface it's made of, which has its friction, density and sounds.</summary>
	public string Surface { get; init; } = "default";

	/// <summary>What errors and warnings about it say it is.</summary>
	public string Node { get; init; }

	/// <param name="by">What to do to it.</param>
	/// <param name="bone">Where the bone it's on is before that, if it has one.</param>
	internal abstract PhysicsShape Resized( in ScaleAndMirror by, Transform? bone );

	/// <summary>Moves it, unless it's on a bone, which has been moved.</summary>
	internal abstract PhysicsShape Moved( Vector3 by, bool isOnBone );
}

/// <summary>Relative to its bone.</summary>
sealed record PhysicsSphere( Vector3 Center, float Radius ) : PhysicsShape
{
	internal override PhysicsShape Resized( in ScaleAndMirror by, Transform? bone ) =>
		this with { Center = by.Point( Center, bone ), Radius = Radius * by.Scale };

	internal override PhysicsShape Moved( Vector3 by, bool isOnBone ) => isOnBone ? this : this with { Center = Center + by };
}

/// <summary>Relative to its bone. It's a sphere if the points are next to each other.</summary>
sealed record PhysicsCapsule( Vector3 From, Vector3 To, float Radius ) : PhysicsShape
{
	internal override PhysicsShape Resized( in ScaleAndMirror by, Transform? bone ) =>
		this with { From = by.Point( From, bone ), To = by.Point( To, bone ), Radius = Radius * by.Scale };

	internal override PhysicsShape Moved( Vector3 by, bool isOnBone ) => isOnBone ? this : this with { From = From + by, To = To + by };
}

/// <summary>Relative to its bone.</summary>
/// <param name="Center">Its middle.</param>
/// <param name="Rotation">Turns it about that.</param>
/// <param name="Size">From one side to the other.</param>
sealed record PhysicsBox( Vector3 Center, Rotation Rotation, Vector3 Size ) : PhysicsShape
{
	internal override PhysicsShape Resized( in ScaleAndMirror by, Transform? bone )
	{
		var place = by.Child( new( Center, Rotation ), bone );
		return this with { Center = place.Position, Rotation = place.Rotation, Size = Size * by.Scale };
	}

	internal override PhysicsShape Moved( Vector3 by, bool isOnBone ) => isOnBone ? this : this with { Center = Center + by };
}

/// <summary>Relative to its bone. It has 16 sides.</summary>
sealed record PhysicsCylinder( Vector3 From, Vector3 To, float Radius ) : PhysicsShape
{
	internal override PhysicsShape Resized( in ScaleAndMirror by, Transform? bone ) =>
		this with { From = by.Point( From, bone ), To = by.Point( To, bone ), Radius = Radius * by.Scale };

	internal override PhysicsShape Moved( Vector3 by, bool isOnBone ) => isOnBone ? this : this with { From = From + by, To = To + by };
}

/// <summary>A shape made from points, which are placed first.</summary>
abstract record PlacedShape : PhysicsShape
{
	public PhysicsPlacement Placement { get; init; } = new();

	internal override PhysicsShape Resized( in ScaleAndMirror by, Transform? bone ) =>
		this with { Placement = Placement with { Then = Placement.Then * by.PointMatrix( Placement.OnBone ? bone : null ) } };

	/// <summary>Points in the model's space move even for a shape on a bone.</summary>
	internal override PhysicsShape Moved( Vector3 by, bool isOnBone ) =>
		isOnBone && Placement.OnBone ? this : this with { Placement = Placement with { Then = Placement.Then * Matrix4x4.CreateTranslation( by ) } };
}

/// <summary>The convex hull of some points.</summary>
sealed record PhysicsHull( Vector3[] Points ) : PlacedShape;

/// <summary>
/// Hulls around geometry, in its own units: PhysicsHullFile, and PhysicsHullFromRender, which has <see cref="HullPieces.Single"/>
/// or another, and always <see cref="HullSimplification.MergeFaces"/>. Ones that come out too complex are left out with a warning.
/// </summary>
sealed record PhysicsHulls( PhysicsGeometry[] Geometry ) : PlacedShape
{
	public HullPieces Pieces { get; init; }

	internal HullOptions Options { get; init; } = new();
}

/// <summary>Which parts of geometry get a hull each.</summary>
enum HullPieces
{
	/// <summary>One around everything.</summary>
	Single,

	/// <summary>One for each mesh.</summary>
	Mesh,

	/// <summary>One for each set of faces that are joined by their vertices.</summary>
	Element
}

/// <summary>
/// Triangles, which only things that can move collide with: a body with one never moves by itself. A body's meshes
/// become one.
/// </summary>
sealed record PhysicsMesh( PhysicsGeometry[] Geometry ) : PlacedShape
{
	/// <summary>
	/// Geometry with more vertices than this is simplified, each of its groups down to this many. Fewer than 3 is no limit.
	/// </summary>
	public int MaxVertices { get; init; }

	/// <summary>How far simplifying may move the surface. Above 0 everything's simplified.</summary>
	public float MaxError { get; init; }
}

/// <summary>A mesh of a file or a model.</summary>
/// <param name="Vertices">Including ones without triangles, which are in hulls too.</param>
/// <param name="Triangles">Three indices each, counter-clockwise from the front.</param>
sealed partial record PhysicsGeometry( Vector3[] Vertices, int[] Triangles )
{
	/// <summary>Which group each triangle is in, such as its material. Null when there's one.</summary>
	public int[] Groups { get; init; }
}

/// <summary>How a shape's points get from where a file or node has them to its bone.</summary>
sealed record PhysicsPlacement
{
	/// <summary>Turns their units into inches.</summary>
	public float Scale { get; init; } = 1;

	/// <summary>Moves them after they're rotated, in their own units.</summary>
	public Vector3 Offset { get; init; }

	/// <summary>Turns them about their origin.</summary>
	public Rotation Rotation { get; init; } = Rotation.Identity;

	/// <summary>Moves a side or the middle of <see cref="Bounds"/> to the origin, for each axis.</summary>
	public (PhysicsAlignment X, PhysicsAlignment Y, PhysicsAlignment Z) Align { get; init; }

	/// <summary>What to align by. Shapes made from geometry use what that takes up when there's none.</summary>
	public BBox? Bounds { get; init; }

	/// <summary>Their origin is the bone's, rather than the model's.</summary>
	public bool OnBone { get; init; }

	/// <summary>What happens to them once they're placed, with row vectors, before those in the model become the bone's.</summary>
	internal Matrix4x4 Then { get; init; } = Matrix4x4.Identity;

	internal bool TurnsFaces => Then.GetDeterminant() < 0;

	/// <param name="points">What to place.</param>
	/// <param name="bone">Where their bone is in the model.</param>
	/// <param name="bounds">What to align by when nothing says.</param>
	internal Vector3[] ToBone( Vector3[] points, in Transform bone, BBox? bounds )
	{
		var box = Bounds ?? bounds ?? default;
		var align = new Vector3( Side( Align.X, box.Mins.x, box.Maxs.x ), Side( Align.Y, box.Mins.y, box.Maxs.y ), Side( Align.Z, box.Mins.z, box.Maxs.z ) );
		var matrix = Matrix4x4.CreateScale( Scale ) * Matrix4x4.CreateFromQuaternion( Rotation ) * Matrix4x4.CreateTranslation( (Offset - align) * Scale );
		matrix *= Then;
		if ( !OnBone )
		{
			Matrix4x4.Invert( ScaleAndMirror.Pose( bone ), out var toBone );
			matrix *= toBone;
		}

		var placed = new Vector3[points.Length];
		for ( var i = 0; i < points.Length; i++ ) placed[i] = System.Numerics.Vector3.Transform( points[i], matrix );
		return placed;

		static float Side( PhysicsAlignment side, float min, float max ) => side switch
		{
			PhysicsAlignment.Min => min,
			PhysicsAlignment.Center => (min + max) * 0.5f,
			PhysicsAlignment.Max => max,
			_ => 0,
		};
	}
}

enum PhysicsAlignment
{
	None,
	Min,
	Center,
	Max
}

/// <summary>Changes to the body on a bone.</summary>
sealed record PhysicsBodySettings
{
	/// <summary>Which body. Empty for the one shapes without a bone share, which also gets the ones for bones without shapes.</summary>
	public string Bone { get; init; } = "";

	/// <summary>Zero for what its shapes and their surfaces come to.</summary>
	public float Mass { get; init; }

	public float InertiaScale { get; init; } = 1;

	public float LinearDamping { get; init; }

	public float AngularDamping { get; init; }

	public float GravityScale { get; init; } = 1;

	/// <summary>Relative to the bone. Only used with <see cref="OverrideMassCenter"/>.</summary>
	public Vector3 MassCenter { get; init; }

	public bool OverrideMassCenter { get; init; }

	/// <inheritdoc cref="PhysicsShape.Node"/>
	public string Node { get; init; }
}
