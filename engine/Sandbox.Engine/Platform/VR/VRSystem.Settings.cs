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

	/// <summary>The display's refresh rate to ask for, where the runtime lets the app choose; 0 leaves the runtime's.</summary>
	[ConVar( "vr_refresh_rate", ConVarFlags.Saved | ConVarFlags.Protected, Help = "The headset's refresh rate in Hz, where the runtime lets the game choose it; 0 for the runtime's own" )]
	public static float RequestedRefreshRate { get; set; } = 0;

	/// <summary>Locate the eyes again on the render thread just before they draw, closer to when the frame shows.</summary>
	[ConVar( "vr_late_latch", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Locate the eyes again just before they render in VR, for less latency" )]
	public static bool LateLatch { get; set; } = true;

	static float requestedRate;

	/// <summary>Ask for <see cref="RequestedRefreshRate"/> once it changed, picking the closest rate the display has.</summary>
	static void ApplyRefreshRate()
	{
		if ( Session is not { IsRunning: true } || RequestedRefreshRate <= 0 || RequestedRefreshRate == requestedRate ) return;
		requestedRate = RequestedRefreshRate;

		var rates = Session.RefreshRates();
		if ( rates.Length == 0 )
		{
			Log.Info( "The runtime doesn't let games pick the refresh rate" );
			return;
		}

		var closest = rates.MinBy( r => MathF.Abs( r - RequestedRefreshRate ) );
		if ( Session.RequestRefreshRate( closest ) ) Log.Info( $"Asked for {closest}Hz ({string.Join( ", ", rates )} available)" );
	}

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
