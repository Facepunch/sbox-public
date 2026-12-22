namespace Borealis;

/// <summary>
/// Snapshot of host settings shared by all layers and workers for one frame.
/// </summary>
internal readonly struct FrameSettings
{
	public bool AsyncCompute { get; init; }
	public bool ContactShadows { get; init; }
	public bool VolumetricFog { get; init; }
	public Vector3Int VolumetricFogSize { get; init; }
	public bool OcclusionCulling { get; init; }
	public FragmentOcclusion FragmentOcclusion { get; init; }
	public OcclusionDebugView OcclusionDebugView { get; init; }
	public OcclusionEarlyCull OcclusionEarlyCull { get; init; }
	public bool OcclusionFrozen { get; init; }
	public int OcclusionFreezes { get; init; }
	public DebugViews DebugViews { get; init; }
	public ShadowLimits Shadows { get; init; }

	public static FrameSettings Of( RenderHost host ) => new()
	{
		AsyncCompute = host.AsyncCompute,
		ContactShadows = host.ContactShadows,
		VolumetricFog = host.VolumetricFog,
		VolumetricFogSize = host.VolumetricFogSize,
		OcclusionCulling = host.OcclusionCulling,
		FragmentOcclusion = host.FragmentOcclusion,
		OcclusionDebugView = host.OcclusionDebugView,
		OcclusionEarlyCull = host.OcclusionEarlyCull,
		OcclusionFrozen = host.OcclusionFrozen,
		OcclusionFreezes = host.OcclusionFreezes,
		DebugViews = host.DebugViews,
		Shadows = ShadowLimits.Of( host.Shadows ),
	};
}

/// <summary>
/// <see cref="ShadowSettings"/>' values at one moment.
/// </summary>
internal readonly struct ShadowLimits
{
	public int MaxShadows { get; init; }
	public int MaxResolution { get; init; }
	public int MaxResidentMegabytes { get; init; }
	public int Filter { get; init; }
	public int MaxCascades { get; init; }
	public int MaxCascadeResolution { get; init; }
	public float CascadeDistance { get; init; }
	public float DistantShadowDistance { get; init; }
	public int DistantShadowResolution { get; init; }
	public bool CascadesEnabled { get; init; }
	public bool LocalEnabled { get; init; }
	public int MaxUpdatesPerFrame { get; init; }
	public int DepthBias { get; init; }
	public float SlopeScale { get; init; }
	public float SizeCullThreshold { get; init; }

	public static ShadowLimits Of( ShadowSettings settings ) => new()
	{
		MaxShadows = settings.MaxShadows,
		MaxResolution = settings.MaxResolution,
		MaxResidentMegabytes = settings.MaxResidentMegabytes,
		Filter = settings.Filter,
		MaxCascades = settings.MaxCascades,
		// Whole tiles whatever a host's override of the setting gives (the cascades' tiles are 32 texels a side)
		MaxCascadeResolution = ShadowSettings.SnapCascadeResolution( settings.MaxCascadeResolution ),
		CascadeDistance = settings.CascadeDistance,
		DistantShadowDistance = settings.DistantShadowDistance,
		DistantShadowResolution = ShadowSettings.SnapCascadeResolution( Math.Clamp( settings.DistantShadowResolution, 256, 4096 ) ),
		CascadesEnabled = settings.CascadesEnabled,
		LocalEnabled = settings.LocalEnabled,
		MaxUpdatesPerFrame = settings.MaxUpdatesPerFrame,
		DepthBias = settings.DepthBias,
		SlopeScale = settings.SlopeScale,
		SizeCullThreshold = settings.SizeCullThreshold,
	};
}
