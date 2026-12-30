namespace Sandbox;

[Expose]
public sealed class SceneCubemap : SceneLight
{
	public enum ProjectionMode
	{
		[Icon( "panorama_photosphere" )]
		Sphere = 0,

		[Icon( "check_box_outline_blank" )]
		Box = 1,
	}

	int priority;
	ProjectionMode projection;
	bool contactHardening = true;
	Color tint;
	float feathering;
	BBox projectionBounds;
	Texture texture;

	public SceneCubemap( SceneWorld sceneWorld ) : this( sceneWorld, default, BBox.FromPositionAndSize( 0, 1000 ) )
	{
	}

	public SceneCubemap( SceneWorld sceneWorld, Texture texture, BBox bounds ) : this( sceneWorld, texture, bounds, Transform.Zero, Color.White, 0.25f, 1 )
	{
	}

	// Box unless asked: every probe was drawn box-projected before projection was honoured (SkyBox2D's sky probe is made here)
	internal SceneCubemap( SceneWorld sceneWorld, Texture texture, BBox bounds, Transform transform, Color tint, float feathering, int projectionMode = (int)ProjectionMode.Box ) : base()
	{
		Assert.IsValid( sceneWorld );

		MakeManagedLight( sceneWorld, NewDescription( TypeEnvironmentProbe ), Rendering.SceneObjectFlags.IsEnvMap | Rendering.SceneObjectFlags.IsLight | Rendering.SceneObjectFlags.IsIndirectLight );

		// What native's CreateEnvMap gave a new one: the projection asked for, no texture
		projection = (ProjectionMode)projectionMode;
		this.tint = tint;
		this.feathering = feathering;
		projectionBounds = bounds;
		if ( texture.IsValid() ) this.texture = texture;

		Transform = transform;
		Calculate();

		if ( this.texture is not null ) NotifyChanged( Rendering.SceneObjectChange.Settings );
	}

	public int Priority
	{
		get => priority;
		set
		{
			if ( Priority == value )
				return;

			priority = value;
			RenderDirty();
		}
	}

	public ProjectionMode Projection
	{
		get => projection;
		set
		{
			if ( Projection == value )
				return;

			projection = value;
			RenderDirty();
		}
	}

	/// <summary>
	/// Sharpen reflections of surfaces close to what reflects them: the closer the reflected surface, the less roughness
	/// blurs it. On by default.
	/// </summary>
	public bool ContactHardening
	{
		get => contactHardening;
		set
		{
			if ( ContactHardening == value )
				return;

			contactHardening = value;
			RenderDirty();
		}
	}

	internal bool SkyTintBaked
	{
		get;
		set
		{
			if ( field == value )
				return;

			field = value;
			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	public Color TintColor
	{
		get => tint;
		set
		{
			if ( TintColor == value )
				return;

			tint = value;
			RenderDirty();
		}
	}

	public float Feathering
	{
		get => feathering;
		set
		{
			if ( Feathering == value )
				return;

			feathering = value;
			RenderDirty();
		}
	}
	public BBox ProjectionBounds
	{
		get => projectionBounds;
		set
		{
			if ( ProjectionBounds == value )
				return;

			projectionBounds = value;
			RenderDirty();
		}
	}


	internal override void OnTransformChanged( in Transform tx )
	{
		base.OnTransformChanged( tx );
		RenderDirty();
	}

	public Texture Texture
	{
		get => texture;
		set
		{
			if ( Texture == value )
				return;

			texture = value;
			RenderDirty();
		}
	}

	/// <summary>
	/// Marks the cubemap as dirty, to be re-rendered on the next render.
	/// </summary>
	public void RenderDirty()
	{
		Calculate();
		RequiresUpdate = true;

		// Renderers mirroring the scene read the texture and settings again (a probe's texture made anew)
		NotifyChanged( Rendering.SceneObjectChange.Settings );
	}

	/// <summary>
	/// The bounds from the projection box, as <c>CEnvMapSceneObject::CalculateBounds</c> worked them out, or everywhere
	/// (<see cref="KeepInfiniteBounds"/>).
	/// </summary>
	void Calculate()
	{
		if ( infiniteBounds )
		{
			KeepFixedBounds( true );
			return;
		}

		KeepBounds( TransformBounds( Transform, projectionBounds ) );
	}

	bool infiniteBounds;

	/// <summary>
	/// Reflect everywhere, not only in its box (a map's default envmap in a native tool, which native gave infinite bounds).
	/// </summary>
	internal void KeepInfiniteBounds()
	{
		infiniteBounds = true;
		Calculate();
	}

	internal bool RequiresUpdate = true;

	internal override bool OwnsRenderObject => true;

	internal override Borealis.RenderObject MakeRenderObject( Rendering.ISceneWorldRender render ) => new Borealis.EnvMapObject( null, default, Transform.Zero );

	/// <summary>
	/// Its placement, cube, box and blending, as native's binner packs a <c>CEnvMapSceneObject</c>.
	/// </summary>
	internal override void WriteRender( Borealis.RenderObject obj, Rendering.SceneObjectChange change, Rendering.ISceneWorldRender render )
	{
		base.WriteRender( obj, change, render );
		if ( obj is not Borealis.EnvMapObject envMap ) return;

		if ( (change & Rendering.SceneObjectChange.Transform) != 0 )
			envMap.Transform = Transform;

		if ( (change & Rendering.SceneObjectChange.Visibility) != 0 )
			envMap.Visible = RenderingEnabled;

		if ( (change & Rendering.SceneObjectChange.Settings) != 0 )
		{
			envMap.Cubemap = render.ProbeCube( this );
			envMap.ProjectionBounds = ProjectionBounds;
			envMap.Tint = TintColor;
			envMap.Feathering = Feathering;
			envMap.Priority = Priority;
			envMap.Projection = Projection == ProjectionMode.Box ? Borealis.EnvMapProjection.Box : Borealis.EnvMapProjection.Sphere;
			envMap.ContactHardening = ContactHardening;
			envMap.SkyTintBaked = SkyTintBaked;
		}
	}
}
