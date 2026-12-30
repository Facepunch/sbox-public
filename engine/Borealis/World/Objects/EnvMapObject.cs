namespace Borealis;

/// <summary>
/// A probe's parallax correction, as the shaders' <c>EnvMapFlags</c> number it (sbox/light_binner.slangh).
/// </summary>
internal enum EnvMapProjection : uint
{
	Box = 0,
	Sphere = 1,
}

/// <summary>
/// The switches in an envmap record's flags word, as the shaders' <c>EnvMapFlags</c> number them.
/// </summary>
[Flags]
internal enum EnvMapFlags : uint
{
	ContactHardening = 0x100,
	SkyTintBaked = 0x200,
}

/// <summary>
/// Clustered, box-projected reflection probe (<c>CEnvMapSceneObject</c>).
/// Overlaps prefer higher priority, then smaller bounds, with feathered edges.
/// Also supplies ambient light according to <see cref="SceneLighting.AmbientColor"/> alpha.
/// </summary>
public sealed class EnvMapObject : RenderObject
{
	BBox projectionBounds = BBox.FromPositionAndSize( 0, 1000 );
	float feathering = 0.25f;
	LightBinnerFeature.GpuEnvMap packed;
	int packedTransformVersion;
	bool packedValid;

	/// <summary>The probe's size for blend ordering; independent of the camera and feathering.</summary>
	internal float ProjectionSize { get; private set; }

	/// <summary>
	/// Prepare only: reuse the probe's CPU data across views. Texture indices are resolved into the view's own copy in Setup.
	/// </summary>
	internal ref readonly LightBinnerFeature.GpuEnvMap Packed
	{
		get
		{
			if ( !packedValid || packedTransformVersion != TransformVersion )
			{
				packed = LightBinnerFeature.Pack( this );
				packedTransformVersion = TransformVersion;
				packedValid = true;
			}

			return ref packed;
		}
	}

	/// <summary>
	/// Create a transformed, box-projected cubemap probe.
	/// </summary>
	public EnvMapObject( GpuTexture cubemap, BBox projectionBounds, Transform transform )
	{
		Cubemap = cubemap;
		this.projectionBounds = projectionBounds;
		ProjectionSize = projectionBounds.Size.Length;
		Transform = transform;
		UpdateBounds();
	}

	/// <summary>
	/// The captured cubemap. Without one it reflects black, as native's does.
	/// </summary>
	public GpuTexture Cubemap { get; set; }

	/// <summary>
	/// Whether it reflects at all: one hidden by its owner reflects nothing.
	/// </summary>
	public bool Visible { get; set; } = true;

	/// <summary>
	/// Local-space influence and projection bounds.
	/// </summary>
	public BBox ProjectionBounds
	{
		get => projectionBounds;
		set
		{
			projectionBounds = value;
			ProjectionSize = value.Size.Length;
			packedValid = false;
			UpdateBounds();
		}
	}

	/// <summary>
	/// How far past its bounds the probe fades out, in world units. <c>SceneCubemap</c>'s default is 0.25.
	/// </summary>
	public float Feathering
	{
		get => feathering;
		set
		{
			feathering = value;
			packedValid = false;
			UpdateBounds();
		}
	}

	/// <summary>
	/// Multiplied into what it reflects.
	/// </summary>
	public Color Tint
	{
		get;
		set
		{
			field = value;
			packedValid = false;
		}
	} = Color.White;

	/// <summary>
	/// Wins over lower priority probes where they overlap.
	/// </summary>
	public int Priority
	{
		get;
		set
		{
			field = value;
			packedValid = false;
		}
	}

	/// <summary>
	/// How reflections are corrected for the probe's position: against its box, or against the sphere through the box's
	/// corners (<c>SceneCubemap.Projection</c>). Box by default, as probes made here have always been.
	/// </summary>
	internal EnvMapProjection Projection
	{
		get;
		set
		{
			field = value;
			packedValid = false;
		}
	} = EnvMapProjection.Box;

	/// <summary>
	/// Sharpen reflections of surfaces close to what reflects them, instead of blurring by roughness alone
	/// (<c>SceneCubemap.ContactHardening</c>). On by default.
	/// </summary>
	public bool ContactHardening
	{
		get;
		set
		{
			field = value;
			packedValid = false;
		}
	} = true;

	/// <summary>
	/// Whether the probe's tint is already baked into lightmaps/LPV (e.g. <c>SkyBox2D</c>'s sky probe),
	/// so brightness normalization measures the tinted probe instead of the raw cubemap.
	/// </summary>
	internal bool SkyTintBaked
	{
		get;
		set
		{
			field = value;
			packedValid = false;
		}
	}

	/// <summary>
	/// Small projected bounds can still affect visible reflections.
	/// </summary>
	internal override bool SizeCulled => false;

	void UpdateBounds()
	{
		var feather = MathF.Max( feathering, 0 );
		LocalBounds = new BBox( projectionBounds.Mins - feather, projectionBounds.Maxs + feather );
	}
}
