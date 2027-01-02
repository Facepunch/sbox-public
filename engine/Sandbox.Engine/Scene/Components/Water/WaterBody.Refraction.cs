namespace Sandbox;

public sealed partial class WaterBody
{
	/// <summary>
	/// Whether a transmitting water surface shows the scene under it. The surface draws in the opaque pass and reads the
	/// scene as it stood before water, so off draws it as a plain opaque surface.
	/// </summary>
	[ConVar( "r.water.refraction", Help = "Show the scene under transmitting water (0: off, draws the surface opaque)." )]
	internal static bool Refraction { get; set; } = true;

	/// <summary>
	/// Whether either side of the active material lets the scene behind it through.
	/// </summary>
	bool Transmits => Refraction && (MaterialOpacity( ActiveMaterial, false ) < 1 || MaterialOpacity( ActiveMaterial, true ) < 1);
}
