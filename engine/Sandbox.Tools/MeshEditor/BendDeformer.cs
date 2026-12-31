using System;

namespace Editor.MeshEditor;

[Title( "Bend" ), Icon( "rounded_corner" )]
public sealed record BendDeformer : MeshDeformer
{
	public enum BendAxis { Y, Z }

	/// <summary>Rotate around the local Y or Z axis of the deformation volume.</summary>
	[Property] public BendAxis Axis { get; set; }

	/// <summary>Total bend in degrees. Change the sign to bend the other way.</summary>
	[Property, Range( -360, 360 ), Step( 1 )]
	public float Angle { get; set => field = value.Clamp( -360, 360 ); }

	/// <summary>Position along the length that stays fixed.</summary>
	[Property, Range( 0, 1 ), Step( 0.01f )]
	public float Pivot { get; set => field = value.Clamp( 0, 1 ); } = 0.5f;

	/// <summary>Inside radius in units. Zero automatically preserves the inside edge length.</summary>
	[Property, Range( 0, 512, clamped: false ), Step( 1 )]
	public float Radius { get; set => field = Math.Max( 0, value ); }

	public override MeshDeformer Prepare() =>
		Enum.IsDefined( Axis ) && float.IsFinite( Angle ) && float.IsFinite( Radius ) && float.IsFinite( Pivot ) ? this : null;

	// Preserve arc length on the inside edge. The half-angle form avoids cancellation near zero.
	public override Vector3 Map( Vector3 p )
	{
		if ( Angle == 0 ) return p;

		var aroundZ = Axis == BendAxis.Z;
		var angle = (aroundZ ? Angle : -Angle).DegreeToRadian();
		var pivot = (Pivot - 0.5f) * Size.x;
		var radius = Radius > 0 ? Radius : Size.x / MathF.Abs( angle );
		var center = MathF.CopySign( radius + (aroundZ ? Size.y : Size.z) * 0.5f, angle );
		var distance = center - (aroundZ ? p.y : p.z);
		var arc = (p.x - pivot) * angle / Size.x;
		var half = MathF.Sin( arc * 0.5f );
		p.x = pivot + distance * MathF.Sin( arc );
		var lift = distance * 2 * half * half;
		if ( aroundZ ) p.y += lift;
		else p.z += lift;
		return p;
	}
}
