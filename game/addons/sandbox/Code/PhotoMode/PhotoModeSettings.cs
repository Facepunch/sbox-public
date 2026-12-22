namespace Sandbox;

/// <summary>
/// Framing and movement controls for the Photo Mode camera.
/// </summary>
internal sealed class PhotoCameraSettings
{
	/// <summary>
	/// Lens focal length in millimetres on a 24 mm high sensor.
	/// </summary>
	[Property, Group( "#photomode.framing" ), Title( "#photomode.focal_length" ), Range( 8, 300 ), Step( 1 )]
	public float FocalLength
	{
		get => field;
		set => field = value.Clamp( 8, 300 );
	} = 35;

	/// <summary>
	/// Rotation about the optical axis, in degrees.
	/// </summary>
	[Property, Group( "#photomode.framing" ), Title( "#photomode.roll" ), Range( -180, 180 ), Step( 0.1f )]
	public float Roll { get; set; }

	/// <summary>
	/// Shows composition guides in the viewfinder.
	/// </summary>
	[Property, Group( "#photomode.framing" ), Title( "#photomode.thirds" )]
	public bool Thirds { get; set; } = true;

	/// <summary>
	/// Normal flight speed in metres per second.
	/// </summary>
	[Property, Group( "#photomode.movement" ), Title( "#photomode.speed" ), Range( 0.1f, 15 ), Step( 0.1f )]
	public float Speed { get; set; } = 1.3f;

	/// <summary>
	/// Time constant in seconds for position smoothing. Zero follows input immediately.
	/// </summary>
	[Property, Group( "#photomode.movement" ), Title( "#photomode.move_smoothing" ), Range( 0, 2 ), Step( 0.01f )]
	public float MoveSmoothing { get; set; } = 0.1f;

	/// <summary>
	/// Time constant in seconds for pan and tilt smoothing.
	/// </summary>
	[Property, Group( "#photomode.movement" ), Title( "#photomode.look_smoothing" ), Range( 0, 2 ), Step( 0.01f )]
	public float LookSmoothing { get; set; } = 0.1f;

	/// <summary>
	/// Scene playback rate when the local player is alone. Zero freezes the scene.
	/// </summary>
	[Property, Group( "#photomode.time" ), Title( "#photomode.timescale" ), Range( 0, 2 ), Step( 0.05f ), ShowIf( nameof( CanChangeTime ), true )]
	public float TimeScale { get; set; }

	/// <summary>
	/// A client or a host with other players cannot change the simulation speed.
	/// </summary>
	public bool CanChangeTime => Networking.IsHost && Connection.All.Count <= 1;
}

/// <summary>
/// Depth of field settings and the source of the focus distance.
/// </summary>
internal sealed class PhotoLensSettings
{
	/// <summary>
	/// Enables the near and far depth of field layers.
	/// </summary>
	[Property, Group( "#photomode.depth_of_field" ), Title( "#photomode.enabled" )]
	public bool Enabled { get; set; } = true;

	/// <summary>
	/// Maximum blur size outside the focus range, relative to a 1080p image.
	/// </summary>
	[Property, Group( "#photomode.depth_of_field" ), Title( "#photomode.blur_size" ), Range( 0, 100 ), Step( 0.1f )]
	public float BlurSize { get; set; } = 6;

	/// <summary>
	/// Number of iris blades shaping out-of-focus highlights.
	/// </summary>
	[Property, Group( "#photomode.depth_of_field" ), Title( "#photomode.blades" ), Range( 3, 16 )]
	public int Blades { get; set; } = 7;

	/// <summary>
	/// Follow the first surface under the centre of the frame.
	/// </summary>
	[Property, Group( "#photomode.focus" ), Title( "#photomode.center_focus" )]
	public bool CenterFocus { get; set; } = true;

	/// <summary>
	/// Perpendicular distance to the focus plane in metres.
	/// </summary>
	[Property, Group( "#photomode.focus" ), Title( "#photomode.distance" ), Range( 0.1f, 400 ), Step( 0.01f ), HideIf( nameof( CenterFocus ), true )]
	public float Distance { get; set; } = 3;
}

/// <summary>
/// Non-destructive colour, exposure and finish settings for the local view.
/// </summary>
internal sealed class PhotoImageSettings
{
	/// <summary>
	/// Replace the scene's exposure settings for this shot.
	/// </summary>
	[Property, ToggleGroup( "Exposure", Label = "#photomode.exposure" )]
	public bool Exposure { get; set; }

	/// <summary>
	/// Let luminance drive exposure within the specified limits.
	/// </summary>
	[Property, ToggleGroup( "Exposure" ), Title( "#photomode.auto" )]
	public bool AutoExposure { get; set; } = true;

	/// <summary>
	/// Exposure compensation in stops.
	/// </summary>
	[Property, ToggleGroup( "Exposure" ), Title( "#photomode.ev" ), Range( -5, 5 ), Step( 0.1f )]
	public float Compensation { get; set; }

	/// <summary>
	/// Lower automatic exposure limit.
	/// </summary>
	[Property, ToggleGroup( "Exposure" ), Title( "#photomode.min" ), ShowIf( nameof( AutoExposure ), true ), Range( 0.01f, 5 ), Step( 0.01f )]
	public float Minimum { get; set; } = 1;

	/// <summary>
	/// Upper automatic exposure limit.
	/// </summary>
	[Property, ToggleGroup( "Exposure" ), Title( "#photomode.max" ), ShowIf( nameof( AutoExposure ), true ), Range( 0.01f, 5 ), Step( 0.01f )]
	public float Maximum { get; set; } = 3;

	/// <summary>
	/// Colour intensity relative to the source.
	/// </summary>
	[Property, Group( "#photomode.color" ), Title( "#photomode.saturation" ), Range( 0, 2 ), Step( 0.01f )]
	public float Saturation { get; set; } = 1;

	/// <summary>
	/// Tonal contrast relative to the source.
	/// </summary>
	[Property, Group( "#photomode.color" ), Title( "#photomode.contrast" ), Range( 1, 2 ), Step( 0.01f )]
	public float Contrast
	{
		get => field;
		set => field = value.Clamp( 1, 2 );
	} = 1;

	/// <summary>
	/// Brightness multiplier after exposure.
	/// </summary>
	[Property, Group( "#photomode.color" ), Title( "#photomode.brightness" ), Range( 0, 2 ), Step( 0.01f )]
	public float Brightness { get; set; } = 1;

	/// <summary>
	/// Fraction of a frame the shutter is open. Half a frame is a 180 degree shutter.
	/// </summary>
	[Property, Group( "#photomode.finish" ), Title( "#photomode.motion" ), Range( 0, 1 ), Step( 0.01f )]
	public float MotionBlur { get; set; }
}
