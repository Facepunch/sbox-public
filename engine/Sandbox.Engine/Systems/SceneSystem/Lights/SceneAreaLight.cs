namespace Sandbox;

/// <summary>
/// A light that shines forward from a rectangle, for use in a <see cref="SceneWorld"/>.
/// </summary>
[Expose]
public sealed class SceneAreaLight : SceneLight
{
	Borealis.AreaLightShape emitter = new();

	/// <summary>
	/// The rectangle and its beam, as the renderer takes them.
	/// </summary>
	internal Borealis.AreaLightShape Emitter
	{
		get => emitter;
		private set
		{
			value = value.WithBeam( Spread, EdgeSharpness );
			if ( emitter == value ) return;

			// The radius is from the centre: keep how far the light reaches from its surface
			var reach = Reach;
			emitter = value;
			Reach = reach;

			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	/// <summary>
	/// How far the light reaches from its surface. <see cref="SceneLight.Radius"/> is that from its centre, the corners included.
	/// </summary>
	public float Reach
	{
		get => Radius - emitter.HalfDiagonal;
		set => Radius = MathF.Max( value, 0 ) + emitter.HalfDiagonal;
	}

	/// <summary>
	/// The emitter's width and height.
	/// </summary>
	public Vector2 Size
	{
		get => emitter.Size;
		set => Emitter = emitter with { Size = value };
	}

	/// <summary>
	/// The light gives off the same amount in all whatever its size. Without it, each part of its surface does.
	/// </summary>
	public bool NormalizeEnergy
	{
		get => emitter.NormalizeEnergy;
		set => Emitter = emitter with { NormalizeEnergy = value };
	}

	/// <summary>
	/// How wide the beam is before its edges fade, in degrees to each side of forward. 90 lights everything in front.
	/// </summary>
	public float Spread
	{
		get;
		set
		{
			field = value;
			Emitter = emitter;
		}
	} = Borealis.AreaLightShape.WidestSpread;

	/// <summary>
	/// How hard the edges of a beam narrower than 90 degrees are, from 0 to 1.
	/// </summary>
	public float EdgeSharpness
	{
		get;
		set
		{
			field = value;
			Emitter = emitter;
		}
	} = 0.5f;

	public SceneAreaLight( SceneWorld world, Vector3 position, Color color )
	{
		Assert.IsValid( world );

		// Described as a spot light, which is what it is to anything that only knows those
		MakeManagedLight( world, NewDescription( TypeSpot ) );

		LightColor = color;
		Position = position;
		QuadraticAttenuation = 1.0f;
		Reach = 100;
	}

	/// <summary>
	/// The half of its sphere it faces, and the emitter.
	/// </summary>
	private protected override BBox LightBounds()
	{
		var forward = Description.Direction;
		var radius = Radius;

		// Each axis reaches the radius on the side the light faces, and the edge of the half sphere on the other
		float Reaches( float along ) => along >= 0 ? radius : radius * MathF.Sqrt( MathF.Max( 1 - along * along, 0 ) );
		var maxs = new Vector3( Reaches( forward.x ), Reaches( forward.y ), Reaches( forward.z ) );
		var mins = new Vector3( Reaches( -forward.x ), Reaches( -forward.y ), Reaches( -forward.z ) );
		return new BBox( Description.Position - mins, Description.Position + maxs );
	}

	internal override bool OwnsRenderObject => true;

	internal override Borealis.RenderObject MakeRenderObject( Rendering.ISceneWorldRender render ) => new Borealis.LightObject( Borealis.LightObject.LightKind.Area, Transform );
}
