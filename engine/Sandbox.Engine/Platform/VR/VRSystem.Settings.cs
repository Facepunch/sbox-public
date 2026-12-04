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

	/// <summary>Give the compositor each eye's depth, where the runtime takes it, so it reprojects missed frames by depth.</summary>
	[ConVar( "vr_submit_depth", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Give the headset's compositor the eyes' depth, for better reprojection of missed frames" )]
	public static bool SubmitDepth { get; set; } = true;

	/// <summary>The eyes' own upscaling, apart from the desktop's <c>r_upscaling</c>: temporal upscalers ghost more in a headset.</summary>
	[ConVar( "vr_upscaling", ConVarFlags.Saved | ConVarFlags.Protected, Help = "Upscaling for each eye in VR, as r_upscaling: 0 off, 1 stretch, 2 FSR1, 3 FSR3, 4 DLSS" )]
	public static int Upscaling { get; set; } = 0;

	/// <summary>The fraction of an eye's size the scene renders at when <see cref="Upscaling"/> is on.</summary>
	[ConVar( "vr_upscaling_scale", ConVarFlags.Saved | ConVarFlags.Protected, Help = "The scene's resolution in VR when vr_upscaling is on, as a fraction of an eye's, from 0.33 to 1" )]
	public static float UpscalingScale { get; set; } = 0.75f;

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

	/// <summary>
	/// <see cref="Msaa"/> clamped to what the GPU supports, the same way the game window picks its samples.
	/// </summary>
	internal static int EyeSamples => Graphics.RenderMultiSampleToNum( Graphics.BestMultisampleType( Msaa.ToEngineMultisampleType() ) );

	internal static float EyeReflectionScale => Math.Clamp( ReflectionScale, 0.25f, 1.0f );

	/// <summary>
	/// How the eyes upscale, for <see cref="BorealisVulkanUpscaler.Begin"/>, or null when <see cref="Upscaling"/> is off. FSR's
	/// sharpness is its native default.
	/// </summary>
	internal static (BorealisVulkanUpscaler.Mode Mode, float Scale, float Sharpness)? EyeUpscaling
	{
		get
		{
			if ( Upscaling <= 0 ) return null;

			var mode = (BorealisVulkanUpscaler.Mode)Math.Clamp( Upscaling, 1, (int)BorealisVulkanUpscaler.Mode.Dlss );
			var sharpness = mode switch
			{
				BorealisVulkanUpscaler.Mode.Fsr1 => 0.25f,
				BorealisVulkanUpscaler.Mode.Fsr3 => 0.5f,
				_ => 0.0f,
			};

			return (mode, Math.Clamp( UpscalingScale, 0.33f, 1.0f ), sharpness);
		}
	}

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
