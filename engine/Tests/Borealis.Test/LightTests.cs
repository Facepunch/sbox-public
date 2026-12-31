using Borealis;
using Borealis.Features;
using System;

namespace BorealisTests;

/// <summary>
/// Lights packed the way native's <c>CLightBinnerStandard</c> packs them, and spot light bounds.
/// </summary>
[TestClass]
public class LightTests
{
	[TestMethod]
	public void GpuLightMatchesNativeLayout()
	{
		LightBinnerFeature.GpuLight.ValidateLayout();
	}

	/// <summary>
	/// The shader's falloff: saturate( 1 / ( linear * d + quadratic * d^2 ) - bias ).
	/// </summary>
	static float Falloff( in LightBinnerFeature.GpuLight light, float distance )
	{
		var d2 = MathF.Max( distance * distance, 1 );
		var dot = light.LinearFalloff * MathF.Sqrt( d2 ) + light.QuadraticFalloff * d2;
		return Math.Clamp( 1.0f / dot - light.FalloffBias, 0, 1 );
	}

	[TestMethod]
	public void PointLightPacking()
	{
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 10, 20, 30 ), Rotation.FromYaw( 90 ) ) )
		{
			Radius = 200,
			Color = new Color( 2, 3, 4 ),
		};

		var packed = LightBinnerFeature.Pack( light );

		Assert.AreEqual( 1u, packed.Type );
		Assert.AreEqual( 200, packed.Radius );
		Assert.AreEqual( 2, packed.Color.x );

		// Position sits in the last column, which the shader reads as LightToWorld[3]
		Assert.AreEqual( 10, packed.Row0.w );
		Assert.AreEqual( 20, packed.Row1.w );
		Assert.AreEqual( 30, packed.Row2.w );

		// No direction - a sphere point light's rotation would vignette it
		Assert.AreEqual( 0, packed.Row0.x );
		Assert.AreEqual( 0, packed.Row1.x );
		Assert.AreEqual( 0, packed.Row2.x );

		// No cone: every direction passes
		Assert.AreEqual( -1, packed.SpotLightInnerOuterConeCosines.y );

		// Reaches zero exactly at the radius, and is bright close up
		Assert.AreEqual( 0, Falloff( packed, 200 ), 1e-4f );
		Assert.IsTrue( Falloff( packed, 100 ) > 0 );
		Assert.AreEqual( 1, Falloff( packed, 10 ), 1e-4f );
	}

	[TestMethod]
	public void SpotLightPacking()
	{
		var light = new LightObject( LightObject.LightKind.Spot, new Transform( Vector3.Zero, Rotation.LookAt( Vector3.Down ) ) )
		{
			Radius = 500,
			ConeInner = 20,
			ConeOuter = 30,
		};

		var packed = LightBinnerFeature.Pack( light );

		Assert.AreEqual( 3u, packed.Type );

		// Forward is the first column - the shader's LightToWorld[0], which the cone test reads
		Assert.AreEqual( -1, packed.Row2.x, 1e-5f );

		var cones = packed.SpotLightInnerOuterConeCosines;
		Assert.AreEqual( MathF.Cos( 20 * MathF.PI / 180 ), cones.x, 1e-5f );
		Assert.AreEqual( MathF.Cos( 30 * MathF.PI / 180 ), cones.y, 1e-5f );
		Assert.AreEqual( 1 / (cones.x - cones.y), cones.z, 1e-3f );
		Assert.AreEqual( MathF.Tan( 30 * MathF.PI / 180 ), cones.w, 1e-5f );
	}

	static LightObject AreaLight( AreaLightShape shape, float reach = 400 ) =>
		new( LightObject.LightKind.Area, new Transform( Vector3.Zero, Rotation.LookAt( Vector3.Down ) ) )
		{
			Area = shape,
			Radius = reach + shape.HalfDiagonal,
		};

	[TestMethod]
	public void AreaLightPacking()
	{
		var packed = LightBinnerFeature.Pack( AreaLight( new() { Size = new Vector2( 60, 80 ), DoorLength = 20, DoorAngles = new Vector4( 0, 30, 60, 90 ) } ) );

		Assert.AreNotEqual( 0u, packed.Flags & LightBinnerFeature.AreaLight );
		Assert.AreEqual( 0u, packed.Flags & LightBinnerFeature.LightCookieEnabled, "its picture isn't a cookie to shaders that know no area lights" );
		Assert.AreEqual( new Vector2( 30, 40 ), packed.ShapeSize );
		Assert.AreEqual( 450, packed.Radius, 1e-3f, "its reach is from its surface" );
		Assert.AreEqual( new Vector4( 1, 0, 1, 20 ), packed.SpotLightInnerOuterConeCosines );

		// As area_light.slangh reads them: the tangent of half of each angle
		static float Angle( uint packed, uint most ) => 2 * MathF.Atan( (float)packed / most ) * 180 / MathF.PI;
		Assert.AreEqual( 2u, packed.Shape & 0xFF );
		Assert.AreEqual( 0, Angle( packed.ShadowMaskTextureIndex & 0xFFFF, 0xFFFF ), 0.02f, "left" );
		Assert.AreEqual( 30, Angle( packed.Shape >> 8 & 0xFFF, 0xFFF ), 0.02f, "top" );
		Assert.AreEqual( 60, Angle( packed.ShadowMaskTextureIndex >> 16, 0xFFFF ), 0.02f, "right" );
		Assert.AreEqual( 90, Angle( packed.Shape >> 20, 0xFFF ), 0.02f, "bottom" );
	}

	/// <summary>
	/// What a surface facing it far down its axis gets, by the record as the shader reads it: its radiance over its solid angle.
	/// </summary>
	static float FarBrightness( in LightBinnerFeature.GpuLight packed, float distance )
	{
		var area = 4 * packed.ShapeSize.x * packed.ShapeSize.y;
		var radiance = MathF.PI / (packed.QuadraticFalloff * area);
		return radiance * area / (MathF.PI * distance * distance);
	}

	[TestMethod]
	public void AreaLightEnergy()
	{
		// The same from far off whatever its size, and what a spot light of its colour gives
		var small = LightBinnerFeature.Pack( AreaLight( new() { Size = new Vector2( 10, 10 ) } ) );
		var big = LightBinnerFeature.Pack( AreaLight( new() { Size = new Vector2( 80, 40 ) } ) );
		Assert.AreEqual( 1, FarBrightness( small, 100 ), 1e-3f );
		Assert.AreEqual( 1, FarBrightness( big, 100 ), 1e-3f );

		// Or by how much of it there is
		small = LightBinnerFeature.Pack( AreaLight( new() { Size = new Vector2( 10, 10 ), NormalizeEnergy = false } ) );
		big = LightBinnerFeature.Pack( AreaLight( new() { Size = new Vector2( 80, 40 ), NormalizeEnergy = false } ) );
		Assert.AreEqual( 32, FarBrightness( big, 100 ) / FarBrightness( small, 100 ), 1e-2f );
	}

	/// <summary>
	/// A beam is as wide as its spread to every side, and lights more past it the softer it is.
	/// </summary>
	[TestMethod]
	[DataRow( 64, 64 )]
	[DataRow( 100, 20 )]
	[DataRow( 10, 90 )]
	public void AreaLightBeam( float width, float height )
	{
		var emitter = new AreaLightShape { Size = new Vector2( width, height ) };
		Assert.AreEqual( 0, emitter.WithBeam( 90, 1 ).DoorLength );
		Assert.AreEqual( emitter, emitter.WithBeam( 20, 0.5f ).WithBeam( 90, 0.5f ), "a wide open beam has no doors" );

		foreach ( var spread in new[] { 5f, 30, 60, 85 } )
		{
			var widest = float.PositiveInfinity;
			foreach ( var sharpness in new[] { 0, 0.5f, 1 } )
			{
				var shape = emitter.WithBeam( spread, sharpness );
				Assert.AreEqual( new Vector4( spread ), shape.DoorAngles );
				Assert.IsTrue( shape.DoorLength > 0 );

				// A sharper beam lights less past its spread
				var extent = shape.BeamExtent( 1000000 ).Length;
				Assert.IsTrue( extent < widest );
				widest = extent;
			}
		}
	}

	[TestMethod]
	public void AreaLightShadowKind()
	{
		// Light goes everywhere in front of it without doors, or past wide ones: a cube map
		Assert.IsFalse( AreaLight( new() ).ShadowIsProjected );
		Assert.IsFalse( AreaLight( new() { DoorLength = 60, DoorAngles = new Vector4( 0, 0, 80, 0 ) } ).ShadowIsProjected );
		Assert.AreEqual( 1u, LightBinnerFeature.Pack( AreaLight( new() ) ).Type );

		// One projection when they hold it in, as wide as the light goes past the doors' tips from the opposite edge
		var narrow = AreaLight( new() { Size = new Vector2( 30, 20 ), DoorLength = 40, DoorAngles = new Vector4( 0, 0, 0, 0 ) } );
		Assert.IsTrue( narrow.ShadowIsProjected );
		Assert.AreEqual( MathF.Atan2( 30, 40 ) * 180 / MathF.PI + 1, narrow.ShadowCone, 1e-2f );
		Assert.AreEqual( 3u, LightBinnerFeature.Pack( narrow ).Type );
	}

	[TestMethod]
	public void AreaLightBoundsAreInFrontOfIt()
	{
		var world = new RenderWorld();
		var light = AreaLight( new(), 100 );
		light.Radius = 100;
		world.Add( light );

		Assert.AreEqual( -50, world.BoundsCenter[light.Index].z, 1e-3f );
		Assert.AreEqual( new Vector3( 100, 100, 50 ), world.BoundsExtents[light.Index] );

		// Barn doors keep it narrower: from the emitter's edge, no steeper than past a door's tip from the opposite edge
		light.Area = new() { Size = new Vector2( 30, 20 ), DoorLength = 40, DoorAngles = new Vector4( 0, 0, 0, 0 ) };
		var extents = world.BoundsExtents[light.Index];
		var (wide, high) = (15 + 100 * 0.6f, 10 + 100 / MathF.Sqrt( 5 ));
		Assert.AreEqual( MathF.Min( wide, high ), MathF.Min( extents.x, extents.y ), 1e-2f );
		Assert.AreEqual( MathF.Max( wide, high ), MathF.Max( extents.x, extents.y ), 1e-2f );
		Assert.AreEqual( 50, extents.z, 1e-3f );

		// One laid flat holds nothing in to its side
		light.Area = light.Area with { DoorAngles = new Vector4( 90, 0, 0, 0 ) };
		extents = world.BoundsExtents[light.Index];
		Assert.AreEqual( 100, MathF.Max( extents.x, extents.y ), 1e-3f );
		Assert.AreEqual( high, MathF.Min( extents.x, extents.y ), 1e-2f );
	}

	[TestMethod]
	public void SpotLightBoundsCoverTheCone()
	{
		var world = new RenderWorld();
		var light = new LightObject( LightObject.LightKind.Spot, new Transform( Vector3.Zero, Rotation.LookAt( Vector3.Down ) ) )
		{
			Radius = 100,
			ConeOuter = 30,
		};
		world.Add( light );

		var center = world.BoundsCenter[light.Index];
		var extents = world.BoundsExtents[light.Index];

		// Points straight down: reaches 100 below, and sin(30) * 100 = 50 to the sides
		Assert.AreEqual( -50, center.z, 1e-3f );
		Assert.AreEqual( 50, extents.z, 1e-3f );
		Assert.AreEqual( 50, extents.x, 1e-3f );
		Assert.AreEqual( 50, extents.y, 1e-3f );

		// A wide cone keeps to its side of the light too, as native bounds it: sin(80) * 100 to the sides, nothing above
		light.ConeOuter = 80;
		Assert.AreEqual( MathF.Sin( 80 * MathF.PI / 180 ) * 100, world.BoundsExtents[light.Index].x, 1e-3f );
		Assert.AreEqual( -50, world.BoundsCenter[light.Index].z, 1e-3f );
		Assert.AreEqual( 50, world.BoundsExtents[light.Index].z, 1e-3f );
	}
}
