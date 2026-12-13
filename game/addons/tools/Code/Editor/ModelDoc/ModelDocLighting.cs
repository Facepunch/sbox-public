namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	// The exposure range is clamped per rig so a dark rig stays dark
	private sealed record LightRig(
		string Name,
		string Sky,
		Angles SunAngles,
		Color SunColor,
		Color SkyColor,
		Color AmbientColor,
		Angles FillAngles,
		Color FillColor,
		float SkyYaw = 0,
		float MinExposure = 1.0f,
		float MaxExposure = 3.0f,
		float ExposureCompensation = 0,
		Color Background = default );

	private static readonly LightRig[] s_lightRigs =
	[
		new( "Default", "materials/skybox/light_test_default.vmat",
			new Angles( 60, 130, 0 ), Color.White * 1.5f, Color.White * 0.25f, Color.White * 0.4f,
			new Angles( 30, -40, 0 ), Color.White * 0.2f ),
		new( "Sunny", "materials/skybox/skybox_day_01.vmat",
			new Angles( 55, 140, 0 ), new Color( 1.0f, 0.95f, 0.85f ) * 3.0f, new Color( 0.55f, 0.7f, 1.0f ) * 0.5f,
			Color.White * 0.4f, new Angles( 25, -50, 0 ), new Color( 0.75f, 0.85f, 1.0f ) * 0.3f, 0, 1.8f, 3.0f ),
		new( "Overcast", "materials/skybox/skybox_overcast_01.vmat",
			new Angles( 70, 120, 0 ), Color.White * 0.8f, Color.White * 0.6f, Color.White * 0.45f,
			new Angles( 30, -60, 0 ), Color.White * 0.35f ),
		new( "Sunset", "materials/skybox/skybox_sunrise_01.vmat",
			new Angles( 12, 155, 0 ), new Color( 1.0f, 0.75f, 0.5f ) * 2.4f, new Color( 0.4f, 0.45f, 0.7f ) * 0.5f,
			new Color( 0.6f, 0.6f, 0.75f ) * 0.3f, new Angles( 30, -30, 0 ), new Color( 0.5f, 0.6f, 0.9f ) * 0.4f, 0.9f, 2.0f ),
		new( "Dark", "materials/skybox/skybox_dark_01.vmat",
			new Angles( 45, 160, 0 ), new Color( 0.6f, 0.7f, 1.0f ) * 0.9f, new Color( 0.2f, 0.25f, 0.4f ),
			new Color( 0.3f, 0.35f, 0.5f ) * 0.3f, new Angles( 20, -40, 0 ), new Color( 0.4f, 0.5f, 0.8f ) * 0.25f, 0.4f, 0.9f ),
		new( "Interior Studio", "materials/skybox/skybox_studio_02.vmat",
			new Angles( 35, 150, 0 ), Color.White * 2.0f, new Color( 0.5f, 0.6f, 0.75f ), Color.White * 0.35f,
			new Angles( 20, -30, 0 ), new Color( 0.8f, 0.85f, 1.0f ) * 0.6f, 0, 1.0f, 3.0f, 0.4f ),
		new( "Interior Dark", "materials/skybox/skybox_studio_02.vmat",
			new Angles( 30, 145, 0 ), new Color( 1.0f, 0.95f, 0.85f ) * 1.2f, new Color( 0.15f, 0.15f, 0.2f ),
			Color.White * 0.15f, new Angles( 15, -35, 0 ), new Color( 0.6f, 0.65f, 0.8f ) * 0.2f, 0, 1.0f, 2.4f, 0.3f,
			new Color( 0.06f, 0.06f, 0.07f ) )
	];

	private DirectionalLight _fill;
	private AmbientLight _ambient;

	public IEnumerable<string> LightRigNames => s_lightRigs.Select( x => x.Name );

	private LightRig ActiveLightRig => FindRig( View.LightRig );

	private static LightRig FindRig( string name ) =>
		s_lightRigs.FirstOrDefault( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) ) ?? s_lightRigs[0];

	// Startup leaves the sky alone, so a sky picked by hand outlives a restart
	public void ApplyLightRig( string name, bool applyEnvironment = false )
	{
		var rig = FindRig( name );

		View.LightRig = rig.Name;

		if ( _sun.IsValid() )
		{
			_sun.WorldRotation = rig.SunAngles;
			_sun.LightColor = rig.SunColor;
			_sun.SkyColor = rig.SkyColor;
		}

		if ( _ambient.IsValid() )
			_ambient.Color = rig.AmbientColor;

		if ( _sky.IsValid() )
			_sky.WorldRotation = new Angles( 0, rig.SkyYaw, 0 );

		if ( _envmap.IsValid() )
			_envmap.WorldRotation = new Angles( 0, rig.SkyYaw, 0 );

		if ( _fill.IsValid() )
		{
			_fill.WorldRotation = rig.FillAngles;
			_fill.LightColor = rig.FillColor;
			_fill.Shadows = false;
		}

		if ( applyEnvironment )
		{
			SkyMaterialPath = rig.Sky;
			View.Sky = rig.Sky;

			// An opaque Background is the rig asking for a flat backdrop; the sky stays loaded either way so
			// it can still light the model.
			var flat = rig.Background.a > 0;

			if ( flat )
			{
				BackgroundColor = rig.Background;
				View.Background = rig.Background;
			}

			SetSkyVisible( !flat );
		}

		SaveViewOptions();
		ApplySkyLighting();
		ApplyTonemapping();
	}

	public void CycleLightRig( int delta )
	{
		var current = Array.FindIndex( s_lightRigs, x => string.Equals( x.Name, View.LightRig, StringComparison.OrdinalIgnoreCase ) );
		if ( current < 0 )
			current = 0;

		var next = (current + delta + s_lightRigs.Length) % s_lightRigs.Length;
		ApplyLightRig( s_lightRigs[next].Name, true );
		_presenter.ReportStatus( $"Light rig: {s_lightRigs[next].Name}" );
	}

	private void ApplySkyLighting()
	{
		if ( !_envmap.IsValid() )
			return;

		_envmap.Texture = _sky.IsValid() ? _sky.SkyTexture : null;
		_envmap.Enabled = View.LightingFromSky && _envmap.Texture is not null;
	}
}
