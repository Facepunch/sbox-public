namespace Sandbox;

/// <summary>
/// Emits light from the front of a rectangle, like a window, a screen or a softbox.
/// </summary>
[Expose]
[Title( "Area Light" )]
[Category( "Light" )]
[Icon( "wb_iridescent" )]
[EditorHandle( "materials/gizmo/spotlight.png" )]
public class AreaLight : Light
{
	SceneAreaLight _so;
	readonly AreaLightPicture _picture = new();

	/// <summary>
	/// Maximum distance reached by this light, from its surface.
	/// </summary>
	[Property, Group( "Influence", Order = 0 ), Order( 0 )]
	public float Radius
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _so.IsValid() )
				_so.Reach = value;
		}
	} = 500;

	/// <summary>
	/// Width and height of the surface that gives off light. Bigger lights have softer shadows and wider highlights.
	/// </summary>
	[Property, Group( "Beam", Order = 1 ), Order( 0 )]
	public Vector2 Size
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _so.IsValid() )
				_so.Size = value;
		}
	} = new( 64, 64 );

	/// <summary>
	/// How wide the beam is before its edges fade, in degrees to each side of forward. 90 lights everything in front of it.
	/// </summary>
	[Property, Range( 5, 90 ), Group( "Beam", Order = 1 ), Order( 1 )]
	public float Spread
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _so.IsValid() )
				_so.Spread = value;
		}
	} = 90;

	/// <summary>
	/// How hard the edges of the beam are, once <see cref="Spread"/> narrows it.
	/// </summary>
	[Property, Range( 0, 1 ), Group( "Beam", Order = 1 ), Order( 2 ), HideIf( nameof( Spread ), 90f )]
	public float EdgeSharpness
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _so.IsValid() )
				_so.EdgeSharpness = value;
		}
	} = 0.5f;

	/// <summary>
	/// Picture the surface gives off, seen in the light it casts and its reflections.
	/// </summary>
	[Property, Group( "Beam", Order = 1 ), Order( 3 )]
	public Texture Texture
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			UpdatePicture();
		}
	}

	/// <summary>
	/// Give off the same amount of light whatever the size. When off, a bigger light is brighter.
	/// </summary>
	[Property, Group( "Beam", Order = 1 ), Order( 4 ), Advanced]
	public bool NormalizeEnergy
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _so.IsValid() )
				_so.NormalizeEnergy = value;
		}
	} = true;

	void UpdatePicture()
	{
		if ( !_so.IsValid() ) return;

		var picture = _picture.Get( Texture );
		if ( _so.LightCookie != picture ) _so.LightCookie = picture;
	}

	protected override SceneLight CreateSceneObject()
	{
		return _so = new SceneAreaLight( Scene.SceneWorld, WorldPosition, LightColor )
		{
			Size = Size,
			Spread = Spread,
			EdgeSharpness = EdgeSharpness,
			NormalizeEnergy = NormalizeEnergy,
			Reach = Radius,
		};
	}

	// It may be drawn to every frame, or still be loading
	protected override void OnPreRender() => UpdatePicture();

	protected override void OnDisabled()
	{
		base.OnDisabled();
		_picture.Dispose();
	}

	protected override void OnAwake()
	{
		Tags.Add( "light_area" );

		base.OnAwake();
	}

	protected override void DrawGizmos()
	{
		using var scope = Gizmo.PushScope( "light" );

		var half = Size * 0.5f;
		Span<Vector3> corners = [new( 0, half.x, half.y ), new( 0, -half.x, half.y ), new( 0, -half.x, -half.y ), new( 0, half.x, -half.y )];

		// Always there, as the light's own surface isn't drawn
		Gizmo.Draw.Color = LightColor.WithAlpha( Gizmo.IsSelected ? 0.9f : 0.4f );
		for ( int i = 0; i < 4; i++ ) Gizmo.Draw.Line( corners[i], corners[(i + 1) % 4] );

		if ( !Gizmo.IsSelected && !Gizmo.IsHovered )
			return;

		Gizmo.Draw.Line( 0, Vector3.Forward * MathF.Max( half.x, half.y ) );

		if ( Spread >= 90 )
			return;

		// Out to its reach along the edges of the beam
		var (sin, cos) = MathF.SinCos( MathF.Max( Spread, 1 ).DegreeToRadian() );
		var across = half + Radius * sin;
		Span<Vector3> ends = [new( Radius * cos, across.x, across.y ), new( Radius * cos, -across.x, across.y ), new( Radius * cos, -across.x, -across.y ), new( Radius * cos, across.x, -across.y )];
		for ( int i = 0; i < 4; i++ )
		{
			Gizmo.Draw.Line( corners[i], ends[i] );
			Gizmo.Draw.Line( ends[i], ends[(i + 1) % 4] );
		}
	}
}
