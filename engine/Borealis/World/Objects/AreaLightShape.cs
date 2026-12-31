using Borealis.Features;

namespace Borealis;

/// <summary>
/// An area light's emitter: a rectangle facing along the light's forward axis, with a barn door on each edge. The doors only
/// clip the light, they aren't drawn.
/// </summary>
public readonly record struct AreaLightShape
{
	/// <summary>
	/// Past this many degrees from straight forward a light's shadow doesn't fit one projection, so it takes a cube map.
	/// </summary>
	const float WidestProjection = 70;

	/// <summary>
	/// A square emitter with no doors.
	/// </summary>
	public AreaLightShape() { }

	/// <summary>
	/// Width along the light's left axis and height along its up axis.
	/// </summary>
	public Vector2 Size { get; init; } = new( 64, 64 );

	/// <summary>
	/// The light gives off the same amount in all whatever its size. Without it, each part of its surface does.
	/// </summary>
	public bool NormalizeEnergy { get; init; } = true;

	/// <summary>
	/// How far the doors reach from the emitter's edges. Zero for no doors.
	/// </summary>
	public float DoorLength { get; init; }

	/// <summary>
	/// Degrees each door is opened from straight forward (0) to flat with the emitter (90): left, top, right, bottom.
	/// </summary>
	public Vector4 DoorAngles { get; init; } = new( 90, 90, 90, 90 );

	/// <summary>
	/// The widest beam: everything in front of the emitter.
	/// </summary>
	public const float WidestSpread = 90;

	/// <summary>
	/// This emitter with the doors that make a beam fully lit to <paramref name="spread"/> degrees each side of forward from its edges,
	/// fading past there. <paramref name="sharpness"/> goes from 0, a wide fade, to 1, a hard edge.
	/// </summary>
	public AreaLightShape WithBeam( float spread, float sharpness )
	{
		if ( !(spread < WidestSpread) ) return this with { DoorLength = 0, DoorAngles = new( 90, 90, 90, 90 ) };

		spread = MathF.Max( spread, 1 );
		var (sin, cos) = MathF.SinCos( spread.DegreeToRadian() );

		// How much further to the side the last of the light gets than the spread, for each unit forward: more for a wider beam.
		// That's across the emitter from one door's tip to the opposite edge, so longer doors fade over less
		var fade = MathX.Lerp( 1.5f, 0.05f, Math.Clamp( sharpness, 0, 1 ) ) * MathF.Sqrt( sin / cos );
		var half = HalfSize;
		return this with { DoorLength = 2 * MathF.Max( half.x, half.y ) / (fade * cos), DoorAngles = new( spread, spread, spread, spread ) };
	}

	Vector2 HalfSize => new( MathF.Max( Size.x, 0.1f ) * 0.5f, MathF.Max( Size.y, 0.1f ) * 0.5f );

	/// <summary>
	/// From the emitter's centre to a corner: how much further than its reach from the surface its sphere of influence goes.
	/// </summary>
	public float HalfDiagonal => HalfSize.Length;

	/// <summary>
	/// How far to the side anything is lit through the doors, for each unit forward: left or right, then up or down. Infinite
	/// without doors, or with one laid flat.
	/// </summary>
	Vector2 BeamSlope
	{
		get
		{
			if ( DoorLength <= 0 ) return new( float.PositiveInfinity );

			// Far off, light passes a door's tip from the opposite edge of the emitter
			var half = HalfSize;
			var slope = Vector2.Zero;
			for ( int i = 0; i < 4; i++ )
			{
				var (sin, cos) = MathF.SinCos( Math.Clamp( DoorAngles[i], 0, 90 ).DegreeToRadian() );
				var forward = DoorLength * cos;
				var side = i & 1;
				slope[side] = MathF.Max( slope[side], forward > 1e-3f ? (half[side] * 2 + DoorLength * sin) / forward : float.PositiveInfinity );
			}

			return slope;
		}
	}

	/// <summary>
	/// How far to the side of its forward axis the light gets within <paramref name="radius"/> of its centre: left or right, then up
	/// or down.
	/// </summary>
	internal Vector2 BeamExtent( float radius )
	{
		var (half, slope) = (HalfSize, BeamSlope);
		return new( Extent( half.x, slope.x ), Extent( half.y, slope.y ) );

		float Extent( float across, float slope ) => MathF.Min( across + radius * MathF.Sin( MathF.Atan( slope ) ), radius );
	}

	/// <summary>
	/// The widest angle off the forward axis, in degrees, that anything is lit at through the doors, with a degree to spare. Null
	/// when it's too wide for a projected shadow map.
	/// </summary>
	internal float? ShadowCone
	{
		get
		{
			var slope = BeamSlope;
			var cone = MathF.Atan( MathF.Max( slope.x, slope.y ) ).RadianToDegree() + 1;
			return cone <= WidestProjection ? cone : null;
		}
	}

	/// <summary>
	/// Make a light's record this emitter's, <paramref name="radius"/> being its sphere of influence from the emitter's centre. The
	/// record keeps its size, so shaders compiled before area lights still read it: they light with it as a spot light of the same
	/// brightness. <c>sbox/classes/area_light.slangh</c> reads it back.
	/// </summary>
	internal void Pack( ref LightBinnerFeature.GpuLight light, float radius )
	{
		var half = HalfSize;
		light.Type = ShadowCone is null ? LightBinnerFeature.LightTypePoint : LightBinnerFeature.LightTypeSpot;
		light.Flags = (light.Flags | LightBinnerFeature.AreaLight) & ~LightBinnerFeature.LightCookieEnabled;
		light.LightCookieTextureIndex = 0xFFFFFFFF;
		light.ShapeSize = half;
		light.Radius = radius;
		light.RadiusSquared = radius * radius;

		// What it comes to from far off. A light of a given brightness gives a surface facing it all of its colour at 100 units
		light.LinearFalloff = 0;
		light.QuadraticFalloff = NormalizeEnergy ? 1.0f / 10000.0f : MathF.PI / (4 * half.x * half.y);
		light.FalloffBias = 1.0f / (float.Epsilon + radius * radius * light.QuadraticFalloff);

		// To shaders that know no area lights, a spot that fades with the cosine out to 90 degrees
		light.SpotLightInnerOuterConeCosines = new( 1, 0, 1, MathF.Max( DoorLength, 0 ) );

		const uint rectangle = 2; // LightShapeRectangle
		light.Shape = rectangle | PackAngle( DoorAngles.y, 0xFFF ) << 8 | PackAngle( DoorAngles.w, 0xFFF ) << 20;
		light.ShadowMaskTextureIndex = PackAngle( DoorAngles.x, 0xFFFF ) | PackAngle( DoorAngles.z, 0xFFFF ) << 16;
	}

	/// <summary>
	/// An angle from 0 to 90 degrees as the tangent of its half, 0 to 1, which its sine and cosine come from without trigonometry.
	/// </summary>
	static uint PackAngle( float degrees, uint most ) =>
		(uint)MathF.Round( MathF.Tan( Math.Clamp( degrees, 0, 90 ).DegreeToRadian() * 0.5f ) * most );
}
