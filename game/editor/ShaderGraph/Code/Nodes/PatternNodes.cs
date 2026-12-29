using System;

namespace Editor.ShaderGraph;

public enum WavePattern { Bands, Rings }
public enum GradientPattern { Linear, Quadratic, Easing, Diagonal, Spherical, QuadraticSphere, Radial }

public static class PatternNodes
{
	/// <summary>Mask points within Radius of Center. Hardness one gives a sharp edge. The mask is repeated in all four channels.</summary>
	[ShaderNode, Title( "Sphere Mask" ), Category( "Texture" )]
	public static ShaderFunction SphereMask() => new( 4,
		[new( "Coords", 4 ), new( "Center", 4 ), new( "Radius", 1, "1" ), new( "Hardness", 1 )],
		"""
		float offset = distance( Coords, Center ) - Radius;
		float mask = Hardness == 1.0 ? (offset <= 0.0 ? 1.0 : 0.0) : 1.0 - saturate( offset / (1.0 - Hardness) );
		return float4( mask );
		""" ) { Output = "Out" };

	/// <summary>Convert UVs around a center to a scaled radius and angle in turns.</summary>
	[ShaderNode, Category( "Texture" ), Alias( "Polar UV" )]
	public static ShaderFunction PolarCoordinates() => new( 2,
		[ShaderInput.Uv(),
		 new( "Center", 2, "0.5" ) { Description = "Origin for the radius and angle in UV space." },
		 new( "RadialScale", 1, "1" ) { Label = "Radial Scale", Description = "Multiplier for the radius on X." },
		 new( "LengthScale", 1, "1" ) { Label = "Length Scale", Description = "Multiplier for the angle on Y." }],
		"return PolarCoordinates( Coords - Center, RadialScale, LengthScale );", "sbox/procedural.slangh" )
	{
		Channels = "XY",
		OutputDescriptions = new()
		{
			["X"] = "Radius from Center. At the default scale, a distance of 0.5 UV units gives 1.",
			["Y"] = "Angle in turns from positive Y toward positive X, scaled by Length Scale."
		}
	};

	/// <summary>Pick a frame from a sprite sheet. Connect the result to a texture's UVs and drive Frame with Time multiplied by frames per second.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture" ), Alias( "Sprite Sheet", "Atlas", "Flip Book" )]
	public static ShaderFunction Flipbook() => new( 2,
		[ShaderInput.Uv( "UV" ),
		 new( "Columns", 1, "4" ) { IsIndex = true, IntegerDisplay = MathF.Floor, Description = "Frames across the sheet. Fractions round down, with a minimum of one." },
		 new( "Rows", 1, "4" ) { IsIndex = true, IntegerDisplay = MathF.Floor, Description = "Frames down the sheet. Fractions round down, with a minimum of one." },
		 new( "Frame", 1 ) { IntegerDisplay = MathF.Floor, Description = "Zero-based frame, starting at the top left. Wraps in either direction." }],
		"""
		float2 grid = max( floor( float2( Columns, Rows ) ), 1.0 );
		float count = grid.x * grid.y;
		float index = fmod( floor( Frame ), count );
		if ( index < 0.0 ) index += count;
		float row = floor( index / grid.x );
		return (UV + float2( index - row * grid.x, row )) / grid;
		""" );

	/// <summary>Shift UVs using a single height sample. Sample the height map with the original UVs, then feed these coordinates to the material textures.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Title( "Parallax UV" ), Category( "Texture" ), Alias( "Height Offset", "Bump Offset" )]
	public static ShaderFunction ParallaxUV() => new( 2,
		[ShaderInput.Uv( "UV" ),
		 new( "Height", 1, "0.5" ) { Description = "Height map value. White rises toward the viewer, black recedes." },
		 new( "Scale", 1, "0.05" ) { Description = "Relief depth in UV units. Set to zero to disable the offset." },
		 new( "Pivot", 1, "0.5" ) { Description = "Height at which coordinates stay fixed." },
		 new( "View", 3, "mul( float3x3( i.TangentU, i.TangentV, i.Normal ), i.Position - i.Camera )" )
			{ Description = "Tangent-space direction from the camera to the surface. Defaults to the current view." }],
		"""
		float depth = max( abs( View.z ), max( 0.2 * length( View ), 0.00001 ) );
		return UV + View.xy * ((Height - Pivot) * Scale / depth);
		""" );

	/// <summary>Alternating square cells. Scale is the number of cells per UV unit.</summary>
	[ShaderNode, Category( "Texture" ), Alias( "Checker Texture", "Checkerboard" )]
	public static ShaderFunction Checker2D() => new( 1,
		[ShaderInput.Uv( "UV" ), new( "Scale", 1, "8" )],
		"""
		float2 cell = floor( UV * Scale );
		return 2 * frac( (cell.x + cell.y) * 0.5 );
		""" );

	/// <summary>Generate smooth bands along U or rings around the UV origin. Scale sets cycles per UV unit and Phase shifts the wave in turns.</summary>
	[ShaderNode, Title( "Wave Texture" ), Category( "Texture" ), Alias( "Stripes", "Rings" )]
	public static ShaderFunction WaveTexture() => new( 1,
		[ShaderInput.Uv( "UV" ), new( "Scale", 1, "5" ), new( "Phase", 1 )],
		"""
		float distance = Pattern == 0 ? UV.x : length( UV );
		return 0.5 - 0.5 * cos( 6.28318530718 * (distance * Scale + Phase) );
		""" ) { Choice = new ShaderChoice<WavePattern>( "Pattern" ) { Description = "Choose how the waves are arranged in space." } };

	/// <summary>Generate a zero-to-one factor for masks or color ramps. Coordinates default to the mesh UVs in the XY plane.</summary>
	[ShaderNode, Title( "Gradient Texture" ), Category( "Texture" )]
	public static ShaderFunction GradientTexture() => new( 1, [new( "Vector", 3, "float3( i.Uv, 0.0 )" )],
		"""
		float x = saturate( Vector.x );
		switch ( Pattern )
		{
		    case 1: return x * x;
		    case 2: return x * x * (3.0 - 2.0 * x);
		    case 3: return saturate( (Vector.x + Vector.y) * 0.5 );
		    case 4:
		    case 5:
		    {
		        float radius = saturate( 1.0 - length( Vector ) );
		        return Pattern == 4 ? radius : radius * radius;
		    }
		    case 6: return all( Vector.xy == 0.0 ) ? 0.5 : atan2( Vector.y, Vector.x ) / 6.28318530718 + 0.5;
		    default: return x;
		}
		""" ) { Output = "Factor", Choice = new ShaderChoice<GradientPattern>( "Pattern" ) { Description = "Choose how the gradient changes across the coordinates." } };

	/// <summary>Turn a scalar field into a mask with a one-pixel transition around the threshold.</summary>
	[ShaderNode, Title( "Antialiased Step" ), Category( "Math" ), Alias( "AA Step" )]
	public static ShaderFunction AntialiasedStep() => new( 1, [new( "Value", 1 ), new( "Threshold", 1, "0.5" )],
		"""
		float offset = Value - Threshold;
		float width = fwidth( offset );
		return width > 0 ? saturate( offset / width + 0.5 ) : step( 0.0, offset );
		""" ) { UsesScreenDerivatives = true };

	/// <summary>Interpolate two linear RGB colors. Factor zero selects A and one selects B.</summary>
	[ShaderNode, Category( "Color" )]
	public static ShaderFunction MixColor() => new( 3,
		[ShaderInput.Rgb( "A" ), ShaderInput.Rgb( "B", "1" ), new( "Factor", 1, "0.5" )],
		"return lerp( A, B, saturate( Factor ) );" ) { Channels = "RGB" };
}
