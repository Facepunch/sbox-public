namespace Borealis.Vulkan;

/// <summary>Mutually exclusive uses of device-local memory. Resource names stay on the device.</summary>
public enum MemoryCategory : byte
{
	/// <summary>Allocated ranges awaiting registration.</summary>
	Unclassified,
	/// <summary>Material and model textures, including generated texture assets.</summary>
	MaterialTextures,
	/// <summary>Terrain textures.</summary>
	Terrain,
	/// <summary>Baked lighting textures other than probe volumes.</summary>
	Lightmaps,
	/// <summary>Baked light probe volumes.</summary>
	Probes,
	/// <summary>Colour attachments.</summary>
	RenderTargets,
	/// <summary>Depth attachments and depth pyramids.</summary>
	Depth,
	/// <summary>Shadow pool images.</summary>
	Shadows,
	/// <summary>Volumetric fog images.</summary>
	Volumetrics,
	/// <summary>Visibility IDs, scratch images and owner depth.</summary>
	VisibilityTextures,
	/// <summary>Remaining images, including unnamed textures.</summary>
	OtherTextures,
	/// <summary>Vertex streams and geometry pages.</summary>
	Vertices,
	/// <summary>Index buffers, including generated levels.</summary>
	Indices,
	/// <summary>Meshlet pages, jobs and compacted triangles.</summary>
	Meshlets,
	/// <summary>GPU-driven culling regions and Hi-Z visibility buffers.</summary>
	Culling,
	/// <summary>Visibility masks, stamps and compacted draws.</summary>
	Visibility,
	/// <summary>Instance transform buffers.</summary>
	Transforms,
	/// <summary>Cached GPU-driven draw plans.</summary>
	ResidentPlans,
	/// <summary>Upload and readback buffers on this heap.</summary>
	Staging,
	/// <summary>Remaining buffers.</summary>
	OtherBuffers,
	/// <summary>Number of counters needed for a snapshot.</summary>
	Count
}

public sealed unsafe partial class Device
{
	/// <summary>Whether process usage and budget come from VK_EXT_memory_budget.</summary>
	public bool HasMemoryBudget => memoryBudget;

	/// <summary>
	/// Snapshot the same heap as DeviceLocalMemory. The first MemoryCategory.Count entries partition its used bytes.
	/// System-memory fallback is separate, across all heaps. No driver calls or resource enumeration.
	/// </summary>
	public MemoryHeapBudget GetDeviceLocalUsage( Span<long> categories, out long fallbackBytes ) =>
		Allocator.DeviceLocalUsage( categories, out fallbackBytes );

	internal static MemoryCategory CategoryOf( in BufferInfo info )
	{
		if ( info.Memory != MemoryLocation.Device ) return MemoryCategory.Staging;
		var name = info.Name ?? "";
		if ( name.StartsWith( "Borealis visibility", StringComparison.Ordinal ) ) return MemoryCategory.Visibility;
		if ( name.StartsWith( "Borealis GPU-driven cull", StringComparison.Ordinal ) ||
			name.StartsWith( "Borealis Hi-Z", StringComparison.Ordinal ) ) return MemoryCategory.Culling;
		if ( name.StartsWith( "Borealis resident plan", StringComparison.Ordinal ) ) return MemoryCategory.ResidentPlans;
		if ( name.StartsWith( "Borealis transforms", StringComparison.Ordinal ) ) return MemoryCategory.Transforms;
		if ( name.StartsWith( "Borealis ", StringComparison.Ordinal ) && name.Contains( "meshlet", StringComparison.Ordinal ) ) return MemoryCategory.Meshlets;
		if ( (info.Usage & BufferUsage.Index) != 0 ) return MemoryCategory.Indices;
		if ( (info.Usage & BufferUsage.Vertex) != 0 ) return MemoryCategory.Vertices;
		return MemoryCategory.OtherBuffers;
	}

	internal static MemoryCategory CategoryOf( in TextureInfo info )
	{
		var name = info.Name ?? "";
		if ( name.StartsWith( "ShadowPool", StringComparison.Ordinal ) ) return MemoryCategory.Shadows;
		if ( name.StartsWith( "Borealis visibility", StringComparison.Ordinal ) ) return MemoryCategory.VisibilityTextures;
		if ( name.StartsWith( "Borealis ", StringComparison.Ordinal ) && name.Contains( "fog_rt", StringComparison.Ordinal ) ) return MemoryCategory.Volumetrics;
		if ( (info.Usage & TextureUsage.DepthTarget) != 0 || name == "Borealis Depth Chain" ) return MemoryCategory.Depth;
		if ( (info.Usage & TextureUsage.ColorTarget) != 0 ) return MemoryCategory.RenderTargets;
		if ( name.Contains( "env_light_probe_volume", StringComparison.OrdinalIgnoreCase ) ) return MemoryCategory.Probes;
		if ( name.Contains( "/lightmaps/", StringComparison.OrdinalIgnoreCase ) ) return MemoryCategory.Lightmaps;
		if ( name.StartsWith( "terrain/", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "materials/terrain/", StringComparison.OrdinalIgnoreCase ) ) return MemoryCategory.Terrain;
		if ( name.StartsWith( "materials/", StringComparison.OrdinalIgnoreCase ) ||
			name.StartsWith( "models/", StringComparison.OrdinalIgnoreCase ) ||
			name.StartsWith( "textures/", StringComparison.OrdinalIgnoreCase ) ) return MemoryCategory.MaterialTextures;
		return MemoryCategory.OtherTextures;
	}
}
