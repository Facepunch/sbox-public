namespace Sandbox;

public sealed partial class DepthOfField
{
	/// <summary>
	/// Number of blades that form the aperture.
	/// </summary>
	[Property, Group( "Aperture", Order = 20 ), Range( 3, 16 )]
	public int BladeCount
	{
		get => field;
		set => field = Math.Clamp( value, 3, 16 );
	} = 7;

	/// <summary>
	/// Curvature of the iris blades, from straight edges to a circle.
	/// </summary>
	[Property, Group( "Aperture", Order = 20 ), Range( 0f, 1f )]
	public float BladeRoundness { get; set; } = 0.2f;

	/// <summary>
	/// Orientation of the aperture in degrees.
	/// </summary>
	[Property, Group( "Aperture", Order = 20 ), Range( 0f, 360f )]
	public float BladeRotation { get; set; }

	/// <summary>
	/// Horizontal to vertical bokeh aspect ratio. A value of one has equal axes.
	/// </summary>
	[Property, Group( "Aperture", Order = 20 ), Range( 0.5f, 1.5f )]
	public float AnamorphicRatio
	{
		get => field;
		set => field = Math.Clamp( value, 0.5f, 1.5f );
	} = 1f;

	struct FocusPull
	{
		public float StartDistance;
		public float EndDistance;
		public float StartTime;
		public float Duration;
	}

	FocusPull pull;

	/// <summary>
	/// Pull manual focus smoothly to a distance in world units over the specified number of seconds.
	/// A new pull starts from the current distance.
	/// </summary>
	public void RackFocus( float distance, float seconds )
	{
		var start = ManualFocusDistance();
		FocalDistance = Math.Clamp( distance, 1f, 16000f );
		pull = new() { StartDistance = start, EndDistance = FocalDistance, StartTime = Time.Now, Duration = Math.Max( seconds, 0f ) };
	}

	float ManualFocusDistance()
	{
		if ( pull.Duration <= 0 || FocalDistance != pull.EndDistance )
			return FocalDistance;

		var t = Math.Clamp( (Time.Now - pull.StartTime) / pull.Duration, 0f, 1f );
		return MathX.Lerp( pull.StartDistance, pull.EndDistance, t * t * (3 - 2 * t) );
	}

	void BindLens( int bladeCount )
	{
		var roundness = GetWeighted( x => x.BladeRoundness, 1f, true ).Clamp( 0, 1 );
		var angle = GetWeighted( x => x.BladeRotation, 0f, true ).DegreeToRadian();
		var squeeze = MathF.Sqrt( GetWeighted( x => x.AnamorphicRatio, 1f, true ) );

		// Relative area of a radial blend between a regular inscribed polygon and the unit circle.
		var sector = MathF.PI / bladeCount;
		var inset = (1 - roundness) * MathF.Cos( sector );
		var area = roundness * roundness + (2 * roundness * inset * MathF.Asinh( MathF.Tan( sector ) )
			+ inset * inset * MathF.Tan( sector )) / sector;
		command.Attributes.Set( "Aperture", new Vector4( bladeCount, roundness, angle, squeeze ) );
		command.Attributes.Set( "ApertureArea", area );
	}
}
