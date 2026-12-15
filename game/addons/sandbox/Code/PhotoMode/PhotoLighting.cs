namespace Sandbox;

/// <summary>
/// A three-point rig anchored to the picked surface. The lights stay in the world
/// when the photographer moves, and only exist on the local client.
/// </summary>
internal sealed class PhotoLighting
{
	GameObject _root;
	SpotLight _key, _fill, _rim;
	float _heading;

	internal bool Placed => _root.IsValid();

	internal bool Enabled
	{
		get => Placed && _root.Enabled;
		set
		{
			if ( Placed ) _root.Enabled = value;
		}
	}

	/// <summary>
	/// Rotation of the whole rig relative to the original viewing direction.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.position", Order = -1 ), Title( "#photomode.orbit" ), Range( -180, 180 ), Step( 1 )]
	public float Orbit { get; set; }

	/// <summary>
	/// Distance from the selected subject to each lamp, in metres.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.position" ), Title( "#photomode.radius" ), Range( 0.3f, 10 ), Step( 0.1f )]
	public float Radius { get; set; } = 2;

	/// <summary>
	/// Elevation of the key light in degrees.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.position" ), Title( "#photomode.elevation" ), Range( -45, 80 )]
	public float Elevation { get; set; } = 25;

	/// <summary>
	/// Main lamp intensity.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.key" ), Title( "#photomode.power" ), Range( 0, 20 ), Step( 0.1f )]
	public float Key { get; set; } = 5;

	/// <summary>
	/// Tint of the main light.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.key" ), Title( "#photomode.tint" ), ColorUsage( false, false )]
	public Color KeyTint { get; set; } = new( 1, 0.78f, 0.65f );

	/// <summary>
	/// Intensity of the light on the other side of the subject.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.fill" ), Title( "#photomode.power" ), Range( 0, 20 ), Step( 0.1f )]
	public float Fill { get; set; } = 2;

	/// <summary>
	/// Tint of the side fill light.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.fill" ), Title( "#photomode.tint" ), ColorUsage( false, false )]
	public Color FillTint { get; set; } = new( 0.79f, 0.84f, 1 );

	/// <summary>
	/// Intensity of the light behind the subject.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.rim" ), Title( "#photomode.power" ), Range( 0, 20 ), Step( 0.1f )]
	public float Rim { get; set; } = 7;

	/// <summary>
	/// Tint of the rim light.
	/// </summary>
	[Property, Change( nameof( UpdateLights ) ), Group( "#photomode.rim" ), Title( "#photomode.tint" ), ColorUsage( false, false )]
	public Color RimTint { get; set; } = new( 0.68f, 0.77f, 1 );

	internal void Place( GameObject parent, Vector3 point, Rotation view )
	{
		if ( !Placed )
		{
			_root = new GameObject( parent, true, "Photo lights" ) { Flags = parent.Flags };
			_key = Create( "Key" );
			_fill = Create( "Fill" );
			_rim = Create( "Rim" );
		}

		_root.WorldPosition = point;
		_heading = view.Angles().yaw;
		UpdateLights();
	}

	SpotLight Create( string name )
	{
		var light = new GameObject( _root, true, name ) { Flags = _root.Flags }.AddComponent<SpotLight>();
		light.ConeOuter = 42;
		light.ConeInner = 18;
		light.Shadows = true;
		return light;
	}

	void UpdateLights()
	{
		if ( !Placed ) return;

		_root.WorldRotation = Rotation.FromYaw( _heading + Orbit );
		Aim( _key, -45, Elevation, Key, KeyTint );
		Aim( _fill, 65, Elevation * 0.4f, Fill, FillTint );
		Aim( _rim, 165, Elevation, Rim, RimTint );
	}

	void Aim( SpotLight light, float yaw, float pitch, float power, Color tint )
	{
		light.Enabled = power > 0;
		if ( !light.Enabled ) return;

		var distance = Radius.MeterToInch();
		light.LocalRotation = Rotation.From( pitch, yaw, 0 );
		light.LocalPosition = light.LocalRotation.Backward * distance;
		light.Radius = distance * 2.5f;
		light.Intensity = power;
		light.LightColor = tint;
	}

	internal void Clear()
	{
		if ( Placed ) _root.Destroy();
		_root = null;
	}
}
