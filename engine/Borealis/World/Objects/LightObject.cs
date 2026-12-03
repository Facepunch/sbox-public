namespace Borealis;

/// <summary>
/// Point or spot light, equivalent to native's <c>CSceneLightObject</c>.
/// Uses component units; spotlights point along the transform's forward axis.
/// </summary>
public sealed class LightObject : RenderObject
{
	/// <summary>
	/// Supported light shapes.
	/// </summary>
	public enum LightKind
	{
		/// <summary>
		/// Shines every way from its position, out to <see cref="Radius"/>. Its shadow is a cube map.
		/// </summary>
		Point,
		/// <summary>
		/// Shines a cone along its forward axis, <see cref="ConeOuter"/> wide. Its shadow is one projection.
		/// </summary>
		Spot,
	}

	LightKind kind;
	float radius = 400;

	internal override bool SizeCulled => false;
	float coneOuter = 45;

	/// <summary>
	/// A light of a kind, at a transform - a spot points along its forward axis.
	/// </summary>
	public LightObject( LightKind kind, Transform transform )
	{
		this.kind = kind;
		Transform = transform;
		UpdateBounds();
	}

	/// <summary>
	/// Point or spot. Changing it changes the bounds.
	/// </summary>
	public LightKind Kind
	{
		get => kind;
		set
		{
			kind = value;
			UpdateBounds();
		}
	}

	/// <summary>
	/// Linear color. Can go above one - it's the light's brightness too.
	/// </summary>
	public Color Color { get; set; } = Color.White;

	/// <summary>
	/// How far the light reaches. It fades to exactly zero here.
	/// </summary>
	public float Radius
	{
		get => radius;
		set
		{
			radius = MathF.Max( value, 0.0f );
			UpdateBounds();
		}
	}

	/// <summary>
	/// Quadratic falloff, scaled like <c>PointLight.Attenuation</c> - one is a sensible default.
	/// </summary>
	public float Attenuation { get; set; } = 1.0f;

	/// <summary>
	/// Enable shadow maps: cube for point lights, single projection for spots. Defaults to true.
	/// </summary>
	public bool CastShadows { get; set; } = true;

	/// <summary>
	/// Whether it lights at all: a hidden light isn't binned and renders no shadow map, as native's binner skips a light
	/// whose rendering is off (a tool's worklight, switched off).
	/// </summary>
	public bool Visible { get; set; } = true;

	/// <summary>
	/// Zero is the softest the shadow filter goes, one the sharpest - <c>Light.ShadowHardness</c>.
	/// </summary>
	public float ShadowHardness { get; set; }

	/// <summary>
	/// Added to the depth its shadow lookups compare, in the map's depth range, as the sun's is - <c>Light.ShadowBias</c>.
	/// </summary>
	internal float ShadowBias { get; set; }

	/// <summary>What its shadow came to in the last frame a view lit with it, for the editor's inspector.</summary>
	internal Shadows.ShadowReportSlot ShadowReport { get; } = new();

	/// <summary>
	/// Baked light, indexed after dynamic lights instead of clustered (<c>LIGHTTYPE_FLAGS_BAKED</c>).
	/// Requires <see cref="MixedShadows"/> for runtime shadow maps.
	/// </summary>
	public bool Baked { get; set; }

	/// <summary>
	/// Enable runtime shadows for a baked light (<c>LIGHTTYPE_FLAGS_MIXED_SHADOWS</c>).
	/// </summary>
	public bool MixedShadows { get; set; }

	/// <summary>
	/// Baked-light texture index, or -1 for none (<c>BakedLightIndexMapping</c>).
	/// </summary>
	public int BakeIndex { get; set; } = -1;

	/// <summary>
	/// Whether runtime shadows are enabled (<c>CLightBinnerStandard::AddLight</c>).
	/// </summary>
	internal bool RendersShadowMap => CastShadows && (!Baked || MixedShadows);

	/// <summary>
	/// Optional record packed by the bridge (as native's light binner packed it); otherwise pack managed properties.
	/// </summary>
	internal Features.LightBinnerFeature.GpuLight? NativePacked { get; set; }

	/// <summary>
	/// Spot lights: the texture projected along the beam, sampled by its bindless index on the device that draws the frame
	/// (native's packing holds Source 2's), or null for none.
	/// </summary>
	public GpuTexture Cookie { get; set; }

	/// <summary>
	/// Spot lights: angle from the axis, in degrees, where the light starts to fade.
	/// </summary>
	public float ConeInner { get; set; } = 15;

	/// <summary>
	/// Spot lights: angle from the axis, in degrees, where the light has faded out.
	/// </summary>
	public float ConeOuter
	{
		get => coneOuter;
		set
		{
			coneOuter = Math.Clamp( value, 0.0f, 89.0f );
			UpdateBounds();
		}
	}

	/// <summary>
	/// Fit influence bounds: a spot light's cone (its reach along the axis, sin(cone) of it to the sides), as native's
	/// <c>LightDesc_t</c> bounds a spot whatever its angle, so a wide spot behind the camera isn't taken as in view.
	/// </summary>
	void UpdateBounds()
	{
		if ( kind == LightKind.Spot )
		{
			var width = radius * MathF.Sin( coneOuter.DegreeToRadian() );
			LocalBounds = new BBox( new Vector3( 0, -width, -width ), new Vector3( radius, width, width ) );
			return;
		}

		LocalBounds = new BBox( new Vector3( -radius ), new Vector3( radius ) );
	}
}
