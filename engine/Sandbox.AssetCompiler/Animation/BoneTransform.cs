using System.Numerics;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>Where a bone is, usually relative to its parent. In the order compiled animation has them in.</summary>
struct BoneTransform( Vector3 position, Quaternion rotation, float scale = 1 )
{
	public Vector3 Position = position;
	public float Scale = scale;
	public Quaternion Rotation = rotation;

	public static BoneTransform Identity => new( Vector3.Zero, Quaternion.Identity );

	/// <summary>A source's transform, with positions scaled to inches. Its own scale is left out.</summary>
	public static BoneTransform From( in Transform source, float scale ) => new( source.Position * scale, Quaternion.Normalize( source.Rotation ) );

	/// <summary>What <paramref name="child"/> is in the space <paramref name="parent"/> is in.</summary>
	public static BoneTransform operator *( in BoneTransform parent, in BoneTransform child ) => new(
		parent.Position + Rotate( parent.Rotation, child.Position * parent.Scale ), parent.Rotation * child.Rotation, parent.Scale * child.Scale );

	/// <summary>Undoes it. The scale can't be 0.</summary>
	public readonly BoneTransform Inverse()
	{
		var rotation = Quaternion.Conjugate( Rotation );
		return new( Rotate( rotation, -Position / Scale ), rotation, 1 / Scale );
	}

	public static Vector3 Rotate( Quaternion rotation, Vector3 vector ) => System.Numerics.Vector3.Transform( vector, rotation );

	/// <summary>
	/// The same without what rounding left of zeros. A millionth of an inch does nothing, but takes 8 bytes to store where
	/// a zero takes none.
	/// </summary>
	internal readonly BoneTransform Tidy()
	{
		static float Zero( float x, float small ) => MathF.Abs( x ) < small ? 0 : x;
		const float Distance = 1e-6f, Turn = 1e-7f;
		return new( new( Zero( Position.x, Distance ), Zero( Position.y, Distance ), Zero( Position.z, Distance ) ),
			new( Zero( Rotation.X, Turn ), Zero( Rotation.Y, Turn ), Zero( Rotation.Z, Turn ), Zero( Rotation.W, Turn ) ), Zero( Scale, Distance ) );
	}

	internal readonly Kv3Value ToKv3()
	{
		var tidy = Tidy();
		return new Kv3ArrayValue( [tidy.Position.x, tidy.Position.y, tidy.Position.z, tidy.Scale, tidy.Rotation.X, tidy.Rotation.Y, tidy.Rotation.Z, tidy.Rotation.W] );
	}
}

/// <summary>Rotation maths the way the engine blends and measures animation.</summary>
static class BoneMath
{
	/// <summary>The same rotation, with the sign that's nearer to <paramref name="to"/>.</summary>
	public static Quaternion Align( Quaternion to, Quaternion rotation ) => Quaternion.Dot( to, rotation ) < 0 ? -rotation : rotation;

	/// <summary>Turns the same way by a multiple of the angle.</summary>
	public static Quaternion Scale( Quaternion rotation, float scale )
	{
		var axis = new Vector3( rotation.X, rotation.Y, rotation.Z );
		var sine = MathF.Min( axis.Length, 1 );
		var scaled = MathF.Sin( MathF.Asin( sine ) * scale );
		axis *= scaled / (sine + 1.1920929e-7f);
		var w = MathF.Sqrt( MathF.Max( 0, 1 - scaled * scaled ) );
		return new( axis.x, axis.y, axis.z, rotation.W < 0 ? -w : w );
	}

	/// <summary>Part of one rotation, applied after another.</summary>
	public static Quaternion Add( float scale, Quaternion rotation, Quaternion to )
	{
		var part = Scale( rotation, scale );
		return Quaternion.Normalize( part * Align( part, to ) );
	}

	/// <summary>What <paramref name="a"/> has on top of <paramref name="b"/>, in the space around them.</summary>
	public static Quaternion Subtract( Quaternion a, Quaternion b ) => Quaternion.Normalize( a * Align( a, Quaternion.Conjugate( b ) ) );

	/// <summary>In one sweep at a steady speed, the short way around.</summary>
	public static BoneTransform Blend( in BoneTransform a, in BoneTransform b, float t ) =>
		new( Vector3.Lerp( a.Position, b.Position, t, false ), Quaternion.Slerp( a.Rotation, b.Rotation, t ), a.Scale + (b.Scale - a.Scale) * t );

	/// <summary>Eases in and out between 0 and 1.</summary>
	public static float Ease( float t ) => t * t * (3 - 2 * t);

	/// <summary>Roll, pitch and yaw, in radians.</summary>
	public static Quaternion FromEuler( Vector3 angles )
	{
		var (sr, cr) = MathF.SinCos( angles.x * 0.5f );
		var (sp, cp) = MathF.SinCos( angles.y * 0.5f );
		var (sy, cy) = MathF.SinCos( angles.z * 0.5f );
		return new( sr * cp * cy - cr * sp * sy, cr * sp * cy + sr * cp * sy, cr * cp * sy - sr * sp * cy, cr * cp * cy + sr * sp * sy );
	}

	/// <summary>Roll, pitch and yaw, in radians. Pitch is never past straight up or down.</summary>
	public static Vector3 ToEuler( Quaternion q )
	{
		var forwardX = 1 - 2 * (q.Y * q.Y + q.Z * q.Z);
		var forwardY = 2 * (q.X * q.Y + q.W * q.Z);
		var forwardZ = 2 * (q.X * q.Z - q.W * q.Y);
		var flat = MathF.Sqrt( forwardX * forwardX + forwardY * forwardY );
		var pitch = MathF.Atan2( -forwardZ, flat );

		// Looking straight up or down, roll and yaw turn the same way, so it's all yaw
		if ( flat <= 0.001f ) return new( 0, pitch, MathF.Atan2( -2 * (q.X * q.Y - q.W * q.Z), 1 - 2 * (q.X * q.X + q.Z * q.Z) ) );
		return new( MathF.Atan2( 2 * (q.Y * q.Z + q.W * q.X), 1 - 2 * (q.X * q.X + q.Y * q.Y) ), pitch, MathF.Atan2( forwardY, forwardX ) );
	}

	/// <summary>How far it turns about one axis (0 for X), as <see cref="ToEuler"/> gives it.</summary>
	public static float AngleAbout( Quaternion q, int axis )
	{
		var only = Quaternion.Normalize( new( axis == 0 ? q.X : 0, axis == 1 ? q.Y : 0, axis == 2 ? q.Z : 0, q.W ) );
		return float.IsNaN( only.W ) ? 0 : ToEuler( only )[axis];
	}
}
