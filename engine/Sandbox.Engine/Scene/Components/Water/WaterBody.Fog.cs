using Sandbox.Rendering;

namespace Sandbox;

public sealed partial class WaterBody
{
	/// <summary>
	/// Water fog replacing the scene atmosphere in above-water refraction captures, from the material's
	/// through-surface fog: height fog only, in its colour, between the depths below the mean surface where it starts and is
	/// full, along the depth curve. The native height gradient follows world Z, even for rotated water. Null inherits the
	/// scene atmosphere when the material has no fog depth.
	/// </summary>
	internal FogSetup? RefractionFog
	{
		get
		{
			var material = ActiveMaterial;
			var depth = material.GetVector4( "WaterFogDepthRange" );
			float end = float.IsFinite( depth.y ) ? MathF.Max( depth.y, 0 ) : 0;
			float start = float.IsFinite( depth.x ) ? Math.Clamp( depth.x, 0, end ) : 0;
			if ( end <= 0 )
				return null;

			var color = WaterFogColor( material );
			return new FogSetup
			{
				Color = color,
				DistanceEnabled = false,
				SunLightingEnabled = false,
				HeightEnabled = true,
				BaseHeight = SurfaceOrigin.z - end,
				HeightFalloff = end - start,
				HeightExponent = Math.Clamp( WaterFloat( material, "WaterFogDepthCurve", 0.5f ), 0.1f, 4 ),
				HeightColor = color
			};
		}
	}

	/// <summary>
	/// The material's water fog colour, which underwater fog starts from too. Black when it isn't finite.
	/// </summary>
	static Color WaterFogColor( Material material )
	{
		var color = material.GetColor( "WaterFogColor" ).WithAlpha( 1 );
		return float.IsFinite( color.r + color.g + color.b ) ? color : Color.Black;
	}
}
