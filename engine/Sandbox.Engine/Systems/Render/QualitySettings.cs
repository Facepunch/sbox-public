namespace Sandbox.Rendering;

/// <summary>
/// How much a view draws and how finely, as convars the quality profiles set (<c>cfg/quality_profiles.json</c>).
/// </summary>
internal static class QualitySettings
{
	/// <summary>
	/// The scale on the screen width LOD choices see. Under 1 switches models to coarser LODs (and generated levels) nearer
	/// the camera: the low preset's LOD bias.
	/// </summary>
	[ConVar( "r.lod.scale", Min = 0.1f, Max = 4.0f, Help = "Scale on the screen size models pick their LOD by. Under 1 picks coarser LODs nearer the camera." )]
	public static float LodScale { get; set; } = 1.0f;

	/// <summary>
	/// The screen size, in percent of the view, under which an object isn't drawn at all (native's size cull, 0.25%).
	/// </summary>
	[ConVar( "r.sizecull", Min = 0.0f, Max = 5.0f, Help = "Objects smaller than this percentage of the screen aren't drawn. 0 draws everything." )]
	public static float SizeCullPercent { get; set; } = 0.25f;

	/// <summary>
	/// Whether refraction blurs what's behind rough glass, from the frame copy's mips. Off, the copy is made without its mips
	/// and depth-aware mask, and glass refracts sharply.
	/// </summary>
	[ConVar( "r.refraction.blur", Help = "Blur what's seen through rough glass. Off makes the frame copy refraction reads cheaper." )]
	public static bool RefractionBlur { get; set; } = true;

	[ConVar( "volume_fog_width", Max = 512, Help = "Volumetric fog froxels across the view, in steps of 8." )]
	public static int VolumetricFogWidth { get; set; } = 240;

	[ConVar( "volume_fog_height", Max = 512, Help = "Volumetric fog froxels down the view, in steps of 8." )]
	public static int VolumetricFogHeight { get; set; } = 160;

	[ConVar( "volume_fog_depth", Max = 256, Help = "Volumetric fog froxels into the view." )]
	public static int VolumetricFogDepth { get; set; } = 64;

	/// <summary>
	/// Whether foliage, and anything else whose vertices sway in its shader, casts shadows. Such casters are drawn into every
	/// shadow map every frame; off leaves them out.
	/// </summary>
	[ConVar( "r.shadows.foliage", Help = "Swaying foliage (anything whose shader moves its vertices) casts shadows." )]
	public static bool FoliageShadows { get; set; } = true;

	/// <summary>
	/// Whether baked surfaces (lightmaps, probe volumes) take their cube-map specular from their baked irradiance, which the
	/// cubes are normalized to, without sampling the cube maps: the indirect specular keeps its brightness, sharp reflections
	/// go, and lit shading skips the cube loop. The low preset's.
	/// </summary>
	[ConVar( "r.envmaps.simple", Help = "Baked surfaces take their reflections' brightness from their baked lighting instead of sampling the cube maps: cheaper, without sharp reflections." )]
	public static bool SimpleEnvMaps { get; set; }

	/// <summary>
	/// Whether the generated LODs of models and map geometry without LODs of their own may collapse across hard edges and
	/// texture seams: far fewer triangles in the distance, small recessed detail going sooner. Read when the first map makes
	/// its levels: a change applies after a restart.
	/// </summary>
	[ConVar( "r.lod.permissive", Help = "Generated LODs collapse across hard edges and texture seams: fewer triangles, less fine detail in the distance. Applies after a restart." )]
	public static bool PermissiveLods { get; set; }
}
