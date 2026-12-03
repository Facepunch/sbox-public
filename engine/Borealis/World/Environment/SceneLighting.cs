namespace Borealis;

/// <summary>
/// World sun, ambient light, sky and fog settings.
/// </summary>
public sealed class SceneLighting
{
	/// <summary>
	/// The direction sunlight travels, pointing away from the sun.
	/// </summary>
	public Vector3 SunDirection { get; set; } = new Vector3( 0.45f, 0.3f, -0.85f ).Normal;

	/// <summary>
	/// Linear color of the sun. Black turns it off.
	/// </summary>
	public Color SunColor { get; set; } = new Color( 0.9f, 0.85f, 0.75f );

	/// <summary>
	/// Enable sun cascades fitted to the main view.
	/// </summary>
	public bool SunShadows { get; set; } = true;

	/// <summary>
	/// Sun cascade count, clamped to 0–4. Zero retains lighting without shadow maps. Defaults to four.
	/// </summary>
	public int SunShadowCascades
	{
		get;
		set => field = Math.Clamp( value, 0, ShadowSystem.MaxCascades );
	} = 4;

	/// <summary>
	/// Cascade spacing: 0 is uniform, 1 logarithmic with more near-field detail.
	/// </summary>
	public float SunShadowSplitRatio { get; set; } = 0.91f;

	/// <summary>
	/// Zero is the softest the shadow filter goes, one the sharpest - <c>Light.ShadowHardness</c>.
	/// </summary>
	public float SunShadowHardness { get; set; }

	/// <summary>
	/// Extra depth bias on the sun's shadow lookups, scaled per cascade - <c>Light.ShadowBias</c>.
	/// </summary>
	public float SunShadowBias { get; set; }

	/// <summary>
	/// Baked-light index, or -1 for none. Enables indexed sun lighting through <see cref="SunBaked"/>.
	/// </summary>
	public int SunBakeIndex { get; set; } = -1;

	/// <summary>
	/// Exclude static casters from cascades because their shadows are baked
	/// (<c>LIGHTTYPE_FLAGS_BAKED</c>, <c>ShadowMapper.FindOrCreateDirectionalShadowMaps</c>).
	/// </summary>
	public bool SunShadowsBaked { get; set; }

	/// <summary>
	/// Enable sun contact shadows for cameras with stages (<c>DirectionalLight.ContactShadows</c>).
	/// </summary>
	public bool SunContactShadows { get; set; }

	/// <summary>
	/// Sun contribution to volumetric fog (<c>g_DirectionalLightColor.w</c>).
	/// </summary>
	public float SunFogStrength { get; set; } = 1.0f;

	/// <summary>
	/// The camera's volumetric fog (<see cref="VolumetricFogSettings"/>), in a world with <see cref="RenderWorld.FogVolumes"/>.
	/// </summary>
	public VolumetricFogSettings VolumetricFog { get; } = new();

	/// <summary>
	/// Bridge-provided baked sun data (<c>PackBakedDirectionalGPULight</c>).
	/// </summary>
	internal Features.LightBinnerFeature.GpuLight? SunBaked { get; set; }

	/// <summary>
	/// Linear ambient colour. Alpha blends probe lighting (0) with flat ambient (1), matching <c>SceneWorld.AmbientLightColor</c>.
	/// </summary>
	public Color AmbientColor { get; set; } = new Color( 0.12f, 0.14f, 0.18f );

	/// <summary>
	/// Distance and height fog (<c>SceneWorld.GradientFog</c>).
	/// </summary>
	public GradientFogSettings GradientFog { get; set; }

	/// <summary>
	/// Cubemap-coloured fog (<c>SceneCamera.CubemapFog</c>).
	/// </summary>
	public CubemapFogSettings CubemapFog { get; } = new();

	/// <summary>
	/// 2D sky material (<c>SceneSkyBox</c>); null shows clear colour. Add an <see cref="EnvMapObject"/> for sky lighting.
	/// </summary>
	public GpuMaterial SkyMaterial { get; set; }

	/// <summary>
	/// Multiplied into the sky - <c>SceneSkyBox.SkyTint</c>.
	/// </summary>
	public Color SkyTint { get; set; } = Color.White;

	/// <summary>
	/// Sky orientation.
	/// </summary>
	public Rotation SkyRotation { get; set; } = Rotation.Identity;

	/// <summary>
	/// The sky's own fog (<c>SceneSkyBox.FogParams</c>).
	/// </summary>
	public SkyFog SkyFog { get; set; }

	/// <summary>
	/// Wind strength, grass/tree frequencies and high-frequency strength (<c>g_vWindStrengthFreqMulHighStrength</c>).
	/// </summary>
	public Vector4 WindStrengthFreq { get; set; }

	/// <summary>
	/// The wind's direction (<c>g_vWindDirection</c>).
	/// </summary>
	public Vector4 WindDirection { get; set; }

	internal bool SunEnabled => SunColor.r > 0 || SunColor.g > 0 || SunColor.b > 0;

	/// <summary>
	/// The most <see cref="ExtraSuns"/> that light a view; the rest are left out.
	/// </summary>
	public const int MaxExtraSuns = 8;

	/// <summary>
	/// Directional lights besides the sun. Each lights every pixel (the light loop's short list after the binned lights),
	/// with one orthographic shadow map around the camera instead of cascades, and no fog, contact shadows or sky.
	/// </summary>
	public List<ExtraSun> ExtraSuns { get; } = new();

	/// <summary>What the sun's shadow came to in the last frame a view lit with it: its cascades, or why it has none.</summary>
	internal Shadows.ShadowReportSlot SunShadowReport { get; set; } = new();

	/// <summary>What each of <see cref="ExtraSuns"/>' shadows came to, by its place there, likewise.</summary>
	internal Shadows.ShadowReportSlot[] ExtraSunShadowReports { get; } = [new(), new(), new(), new(), new(), new(), new(), new()];
}

/// <summary>
/// A directional light besides the sun (<see cref="SceneLighting.ExtraSuns"/>).
/// </summary>
public struct ExtraSun
{
	/// <summary>
	/// The direction its light travels, pointing away from it.
	/// </summary>
	public Vector3 Direction;

	/// <summary>
	/// Linear color. Black turns it off.
	/// </summary>
	public Color Color;

	/// <summary>
	/// Draw its shadow map.
	/// </summary>
	public bool Shadows;

	/// <summary>
	/// Zero is the softest the shadow filter goes, one the sharpest - <c>Light.ShadowHardness</c>.
	/// </summary>
	public float ShadowHardness;

	/// <summary>
	/// Added to the depth its shadow lookups compare, in the map's depth range - <c>Light.ShadowBias</c>.
	/// </summary>
	internal float ShadowBias;

	/// <summary>
	/// Its shadow map leaves static casters out: their shadows are baked.
	/// </summary>
	public bool ShadowsBaked;

	/// <summary>
	/// Baked-light index that lightmaps and probes reach it by, with <see cref="Baked"/>; read only when that's set.
	/// </summary>
	internal int BakeIndex;

	/// <summary>
	/// Bridge-provided packing for its bake index, as <see cref="SceneLighting.SunBaked"/> is the sun's.
	/// </summary>
	internal Features.LightBinnerFeature.GpuLight? Baked;

	internal readonly bool Enabled => Color.r > 0 || Color.g > 0 || Color.b > 0;
}
