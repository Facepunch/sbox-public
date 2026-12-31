using System.Numerics;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>
/// Makes a model bigger or smaller, and turns it around along some axes, about its origin. What's on a bone goes with it.
/// </summary>
/// <param name="Scale">How many times as big.</param>
/// <param name="MirrorX">What was in front is behind.</param>
/// <param name="MirrorY">What was left is right.</param>
/// <param name="MirrorZ">What was up is down.</param>
/// <param name="FlipBones">Bones point backwards and down, so the limbs of a mirrored skeleton still bend the same way.</param>
readonly record struct ScaleAndMirror( float Scale, bool MirrorX = false, bool MirrorY = false, bool MirrorZ = false, bool FlipBones = false )
{
	Vector3 Axes => new( MirrorX ? -1 : 1, MirrorY ? -1 : 1, MirrorZ ? -1 : 1 );

	/// <summary>Triangles have to go the other way around to face the way they did.</summary>
	public bool TurnsFaces => MirrorX ^ MirrorY ^ MirrorZ;

	/// <summary>Something in the model's space that isn't a bone. Mirroring turns it, since a rotation can't be inside out.</summary>
	public Transform Transform( in Transform transform ) => Turned( transform, false );

	/// <summary>A bone in the model's space.</summary>
	public Transform Bone( in Transform bone ) => Turned( bone, FlipBones );

	/// <summary>Something relative to a bone, or to the model when that's null. <paramref name="bone"/> is where it is before.</summary>
	public Transform Child( in Transform child, Transform? bone ) =>
		bone is { } parent ? Bone( parent ).ToLocal( Transform( parent.ToWorld( child ) ) ) : Transform( child );

	public Vector3 Point( Vector3 point, Transform? bone ) => Child( new( point ), bone ).Position;

	/// <summary>Does to points relative to a bone what <see cref="Point"/> does, as a matrix for row vectors.</summary>
	internal Matrix4x4 PointMatrix( Transform? bone )
	{
		var resize = Matrix4x4.CreateScale( Axes * Scale );
		if ( bone is not { } parent ) return resize;
		Matrix4x4.Invert( Pose( Bone( parent ) ), out var back );
		return Pose( parent ) * resize * back;
	}

	internal static Matrix4x4 Pose( in Transform transform ) => Matrix4x4.CreateFromQuaternion( transform.Rotation ) * Matrix4x4.CreateTranslation( transform.Position );

	Transform Turned( in Transform transform, bool flip )
	{
		var (forward, up) = (transform.Rotation.Forward * Axes, transform.Rotation.Up * Axes);
		if ( flip ) (forward, up) = (-forward, -up);
		var left = Vector3.Cross( up, forward );
		var turned = Quaternion.CreateFromRotationMatrix( new( forward.x, forward.y, forward.z, 0, left.x, left.y, left.z, 0, up.x, up.y, up.z, 0, 0, 0, 0, 1 ) );
		return new( transform.Position * Axes * Scale, turned );
	}
}
