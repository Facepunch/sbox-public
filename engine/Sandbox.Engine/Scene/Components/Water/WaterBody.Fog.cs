using Sandbox.Rendering;

namespace Sandbox;

public sealed partial class WaterBody
{
	/// <summary>
	/// The material's water fog colour, which underwater fog starts from too. Black when it isn't finite.
	/// </summary>
	static Color WaterFogColor( Material material )
	{
		var color = material.GetColor( "WaterFogColor" ).WithAlpha( 1 );
		return float.IsFinite( color.r + color.g + color.b ) ? color : Color.Black;
	}
}
