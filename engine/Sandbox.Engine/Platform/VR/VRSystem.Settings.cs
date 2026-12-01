namespace Sandbox.VR;

internal static partial class VRSystem
{
	/// <summary>Hardware multisampling for each eye. Master's VR fidelity levels all drew eyes at 4x.</summary>
	[ConVar( "vr_msaa", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Multisampling for each eye in VR: 1, 2, 4 or 8" )]
	public static int Msaa { get; set; } = 4;

	/// <summary>The eyes' resolution against the runtime's recommendation: below 1 is cheaper, above 1 sharper.</summary>
	[ConVar( "vr_render_scale", ConVarFlags.Saved | ConVarFlags.Protected, Help = "The eyes' resolution in VR, as a fraction of the runtime's recommended size, from 0.5 to 2" )]
	public static float RenderScale { get; set; } = 1.0f;

	/// <summary>
	/// Planar reflections' resolution in VR against an eye's: each eye draws its own (their parallax differs), so they
	/// cost a full scene each.
	/// </summary>
	[ConVar( "vr_reflection_scale", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Planar reflections' resolution in VR, as a fraction of an eye's, from 0.25 to 1" )]
	public static float ReflectionScale { get; set; } = 1.0f;

	/// <summary>The sample count <see cref="Msaa"/> asks for, as a count the device takes.</summary>
	internal static int EyeSamples => Msaa switch
	{
		>= 8 => 8,
		>= 4 => 4,
		>= 2 => 2,
		_ => 1
	};

	internal static float EyeReflectionScale => Math.Clamp( ReflectionScale, 0.25f, 1.0f );

	/// <summary>
	/// An eye's size: the runtime's recommendation scaled by <paramref name="scale"/> (0.5 to 2), no bigger than the
	/// runtime allows and at least a pixel.
	/// </summary>
	internal static Vector2Int EyeSizeFor( Vector2Int recommended, Vector2Int max, float scale )
	{
		scale = Math.Clamp( scale, 0.5f, 2.0f );
		var width = (int)MathF.Round( recommended.x * scale );
		var height = (int)MathF.Round( recommended.y * scale );

		if ( max.x > 0 ) width = Math.Min( width, max.x );
		if ( max.y > 0 ) height = Math.Min( height, max.y );

		return new Vector2Int( Math.Max( width, 1 ), Math.Max( height, 1 ) );
	}

	/// <summary>The eyes' size now, for the session's runtime and <see cref="RenderScale"/>.</summary>
	internal static Vector2Int EyeSize => Session is null ? default : EyeSizeFor( Session.EyeSize, Session.MaxEyeSize, RenderScale );
}
