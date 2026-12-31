using System.Numerics;
using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Packs lights, probes and decals into the cluster grid used by <c>CLightBinnerStandard</c> and
/// <c>ClusteredCullingLayer</c>. Shadow indices are assigned before upload.
/// </summary>
internal sealed partial class LightBinnerFeature : RenderFeature
{
	/// <summary>
	/// Native's <c>kMaxLights</c>.
	/// </summary>
	public const int MaxLights = 2048;

	const int ClusterCountX = 24, ClusterCountY = 16, ClusterCountZ = 48;
	const int ClusterCount = ClusterCountX * ClusterCountY * ClusterCountZ;
	const int MaxLightsPerCluster = 64;

	/// <summary>
	/// Native's <c>kMaxEnvMaps</c>, and the envmap slots per cluster the engine's <c>ClusteredCullingLayer</c> gives.
	/// </summary>
	public const int MaxEnvMaps = 256;
	const int MaxEnvMapsPerCluster = 32;

	static readonly StringToken LightBufferName = new( "BinnedLightBufferV2" );
	static readonly StringToken NoBakedLightShadowsName = new( "NoBakedLightShadows" );
	static readonly StringToken NoClusteredLightShadowsName = new( "NoClusteredLightShadows" );
	static readonly StringToken NoAreaLightsName = new( "NoAreaLights" );
	static readonly StringToken EnvMapBufferName = new( "BinnedEnvMapBuffer" );
	static readonly StringToken ClusterConstantsName = new( "ClusteredLightingConstants" );

	/// <summary>
	/// Shared culling and shading constants (<c>ClusteredLightingConstants</c>).
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct ClusterConstants
	{
		public Vector4 Counts;         // xyz = counts, w = total
		public Vector4 InvCounts;      // xyz = 1 / counts
		public Vector4 ZParams;        // x = log scale, y = log bias, z = near, w = far
		public Vector4 ScreenParams;   // xy = size, zw = 1 / size
		public Vector4 Capacities;     // light, envmap, decal slots per cluster; w = 1 to cull envmaps by box (not captures)
	}

	readonly UploadRing<GpuLight> lightRing = new( "Borealis lights" );
	readonly UploadRing<GpuEnvMap> envMapRing = new( "Borealis envmaps" );
	GpuLight[] lights = new GpuLight[64];
	LightObject[] packedObjects = new LightObject[64];
	float[] packedScreenSize = new float[64];
	GpuMaterial cullingShader;

	// The cluster lists: a section per item type, lights, envmaps then decals (ClusterCulling.hlsl)
	GpuBuffer<uint> clusterCounts, clusterIndices;

	// Each type's slots per cluster this frame: what the view's items need, rounded up so the index list rarely resizes
	int lightCapacity, envMapCapacity, decalCapacity;

	/// <summary>
	/// The feature also collects environment maps and decals through <see cref="Accepts"/>.
	/// </summary>
	public override Type ObjectType => typeof( LightObject );

	internal override bool Accepts( Type type ) => typeof( LightObject ).IsAssignableFrom( type ) || typeof( EnvMapObject ).IsAssignableFrom( type ) || typeof( DecalObject ).IsAssignableFrom( type );

	/// <summary>
	/// Environment maps binned for the current view.
	/// </summary>
	public int EnvMapCount { get; private set; }

	/// <summary>
	/// Lights binned for the current view.
	/// </summary>
	public int Count { get; private set; }

	/// <summary>
	/// Visible lights in GPU priority order.
	/// </summary>
	internal ReadOnlySpan<LightObject> PackedLights => packedObjects.AsSpan( 0, Count );

	/// <summary>The visible lights past the most a view packs (<see cref="MaxLights"/>), which light nothing this frame.</summary>
	internal List<LightObject> Unpacked { get; } = new();

	/// <summary>
	/// The binned probes, in the order they blend.
	/// </summary>
	internal ReadOnlySpan<EnvMapObject> PackedEnvMaps => envMapObjects.AsSpan( 0, EnvMapCount );

	/// <summary>
	/// The binned lights as the GPU gets them.
	/// </summary>
	internal ReadOnlySpan<GpuLight> PackedGpuLights => lights.AsSpan( 0, Count );

	/// <summary>
	/// GPU lights, the extra suns and their baked entries, optional baked sun, then a black fallback for unmapped bake indices.
	/// </summary>
	internal ReadOnlySpan<GpuLight> UploadedLights => lights.AsSpan( 0, Count + extraLights );

	/// <summary>
	/// Bounding-sphere screen size for shadow selection (<c>CFrustum::ComputeScreenSize</c>).
	/// </summary>
	internal float ScreenSize( int packed ) => packedScreenSize[packed];

	/// <summary>
	/// Assign a projected/cube shadow index before light upload.
	/// </summary>
	internal void SetShadowMapIndex( int packed, uint shadowIndex ) => lights[packed].ShadowMapIndex = shadowIndex;

	internal override void Prepare( RenderWorld world, ViewPass pass, TransformBuffer transforms )
	{
		Count = 0;
		DynamicCount = 0;

		var objects = world.Objects;
		var extents = world.BoundsExtents;
		var visible = pass.Visible( this );
		PrepareDecals( objects, visible );
		PrepareEnvMaps( objects, visible );

		var span = CollectionsMarshal.AsSpan( visible );
		SortByImportance( objects, extents, span, pass.View );

		// Priority-sorted dynamic lights precede indexed baked lights (CLightBinnerStandard::CullAndSortLights).
		Unpacked.Clear();
		PackLights( objects, extents, span, pass.View, baked: false );
		DynamicCount = Count;
		PackLights( objects, extents, span, pass.View, baked: true );

		// Don't keep removed lights alive
		packedObjects.AsSpan( Count ).Clear();

		MapBakedLights( world.Lighting );
	}

	void PackLights( ReadOnlySpan<RenderObject> objects, ReadOnlySpan<Vector3> extents, ReadOnlySpan<int> span, RenderView view, bool baked )
	{
		for ( int i = 0; i < span.Length; i++ )
		{
			var light = (LightObject)objects[span[i]];
			if ( light.Baked != baked || light.Radius <= 0 || !light.Visible ) continue;

			// Reserve two native light slots for the baked sun and black fallback. Keep overflow lights for inspector reports.
			if ( Count == MaxLights - 2 )
			{
				Unpacked.Add( light );
				continue;
			}

			EnsureLightCapacity( Count + 1 );
			packedObjects[Count] = light;
			packedScreenSize[Count] = span.Length < 2
				? ComputeScreenSize( light.Transform.Position.Distance( view.Position ), extents[span[i]], MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f ) )
				: -sortKeys[i].Size;
			lights[Count] = light.NativePacked ?? Pack( light );
			if ( light.Cookie is { } cookie )
			{
				lights[Count].LightCookieTextureIndex = Borealis.Gpu.GpuContext.BindlessIndex( cookie );

				// An area light's is its emitter's picture, not projected along the beam
				if ( light.Kind != LightObject.LightKind.Area ) lights[Count].Flags |= LightCookieEnabled;
			}

			Count++;
		}
	}

	void EnsureLightCapacity( int count )
	{
		if ( count <= lights.Length ) return;

		// The extra suns, and their baked entries, go after the slots native's limit leaves
		var size = Math.Min( Math.Max( count, lights.Length * 2 ), MaxLights + 2 * SceneLighting.MaxExtraSuns );
		Array.Resize( ref lights, size );
		Array.Resize( ref packedObjects, size );
		Array.Resize( ref packedScreenSize, size );
	}

	/// <summary>
	/// Map bake indices to packed lights, including the sun; missing lights use a black fallback
	/// (<c>CLightBinnerStandard::AllocateLights</c>).
	/// </summary>
	void MapBakedLights( SceneLighting lighting )
	{
		bakedIndexMapping.AsSpan().Fill( -1 );

		for ( int i = 0; i < Count; i++ )
		{
			var index = packedObjects[i].BakeIndex;
			if ( index >= 0 && index < bakedIndexMapping.Length ) bakedIndexMapping[index] = i;
		}

		extraLights = 0;
		EnsureLightCapacity( Count + 2 + 2 * SceneLighting.MaxExtraSuns );
		PackExtraSuns( lighting );

		SunIndexed = lighting.SunBaked is not null && lighting.SunBakeIndex >= 0 && lighting.SunBakeIndex < bakedIndexMapping.Length;
		if ( lighting.SunBaked is { } sun && SunIndexed )
		{
			bakedIndexMapping[lighting.SunBakeIndex] = Count + extraLights;
			lights[Count + extraLights++] = sun;
		}

		var dummy = Count + extraLights;
		dummySlot = dummy;
		lights[Count + extraLights++] = default;

		foreach ( ref var mapping in bakedIndexMapping.AsSpan() )
		{
			if ( mapping < 0 ) mapping = dummy;
		}
	}

	readonly int[] bakedIndexMapping = new int[256];

	/// <summary>
	/// Baked surfaces read an indexed sun through the baked light loop. Other surfaces use direct sun lighting.
	/// </summary>
	internal bool SunIndexed { get; private set; }
	int extraLights;
	int dummySlot;

	/// <summary>
	/// Whether the baked light loop needs shadow filtering. The black fallback contributes no light.
	/// </summary>
	bool BakedLightsShadowed()
	{
		foreach ( var slot in bakedIndexMapping )
		{
			if ( slot != dummySlot && lights[slot].ShadowMapIndex != 0xFFFFFFFF ) return true;
		}

		return false;
	}

	/// <summary>
	/// Whether a light the clusters list (the first <see cref="DynamicCount"/>) has a shadow map.
	/// </summary>
	bool ClusteredLightsShadowed()
	{
		for ( int i = 0; i < DynamicCount; i++ )
		{
			if ( lights[i].ShadowMapIndex != 0xFFFFFFFF ) return true;
		}

		return false;
	}

	/// <summary>
	/// Whether any of the view's lights, clustered or baked, is an area light.
	/// </summary>
	bool HasAreaLights()
	{
		for ( int i = 0; i < Count; i++ )
		{
			if ( (lights[i].Flags & AreaLight) != 0 ) return true;
		}

		return false;
	}

	/// <summary>
	/// Where each bake index's light is in the light buffer, for <c>ViewLightingConfigV2.BakedLightIndexMapping</c>.
	/// </summary>
	internal ReadOnlySpan<int> BakedIndexMapping => bakedIndexMapping;

	/// <summary>
	/// Of the binned lights, how many are dynamic - the first ones, which the clusters hold. The rest are baked.
	/// </summary>
	public int DynamicCount { get; private set; }

	/// <summary>
	/// Baked lights binned for the current view, after the dynamic ones.
	/// </summary>
	public int BakedCount => Count - DynamicCount;

	/// <summary>
	/// Upload lights and dispatch clustering before any render pass.
	/// </summary>
	internal override void Setup( GpuContext context, ViewPass pass )
	{
		EnsureResources();
		SizeClusterIndices();

		var view = pass.View;

		var attributes = context.Attributes;

		// A specialization constant: the baked loop leaves the shadow filters out when no light it reaches has a map
		attributes.Set( NoBakedLightShadowsName, BakedLightsShadowed() ? 0 : 1 );
		attributes.Set( NoClusteredLightShadowsName, ClusteredLightsShadowed() ? 0 : 1 );
		attributes.Set( NoAreaLightsName, HasAreaLights() ? 0 : 1 );

		ResolveCubemaps();

		PackDecals();

		// The uploads write separate buffers and have no intervening readers.
		GpuBuffer lightBuffer, envMapBuffer, decalBuffer, decalExtraBuffer;
		context.BeginBufferUploadBatch();
		try
		{
			lightBuffer = lightRing.Upload( context, UploadedLights );
			envMapBuffer = envMapRing.Upload( context, envMaps.AsSpan( 0, EnvMapCount ) );
			decalBuffer = decalRing.Upload( context, decals.AsSpan( 0, DecalCount ) );
			decalExtraBuffer = decalExtraRing.Upload( context, decalExtras.AsSpan( 0, decalExtraWords ) );
		}
		finally
		{
			context.EndBufferUploadBatch();
		}

		attributes.Set( LightBufferName, lightBuffer );
		attributes.Set( EnvMapBufferName, envMapBuffer );
		attributes.Set( DecalBufferName, decalBuffer );
		attributes.Set( DecalExtraBufferName, decalExtraBuffer );
		attributes.Set( "ClusterItemCounts", clusterCounts );
		attributes.Set( "ClusterItemIndices", clusterIndices );

		// Z slices are logarithmic between the view's near and far planes, as ClusteredCullingLayer does
		var near = MathF.Max( view.ZNear, 0.0001f );
		var far = MathF.Max( view.ZFar, near + 0.01f );
		var logScale = ClusterCountZ / MathF.Log( far / near );
		var width = MathF.Max( view.Viewport.Width, 1 );
		var height = MathF.Max( view.Viewport.Height, 1 );

		context.SetConstants( ClusterConstantsName, new ClusterConstants
		{
			Counts = new( ClusterCountX, ClusterCountY, ClusterCountZ, ClusterCount ),
			// InvCounts.w carries PrimarySunIndexed (sbox/light_binner.slangh).
			InvCounts = new( 1.0f / ClusterCountX, 1.0f / ClusterCountY, 1.0f / ClusterCountZ, SunIndexed ? 1 : 0 ),
			ZParams = new( logScale, -MathF.Log( near ) * logScale, near, far ),
			ScreenParams = new( width, height, 1.0f / width, 1.0f / height ),

			// Cube captures skip the probe-space box test to retain probes at the edges of their faces.
			Capacities = new( lightCapacity, envMapCapacity, decalCapacity, view.Capture ? 0 : 1 ),
		} );

		// An execution dependency suffices before overwriting cluster data read by the previous frame.
		foreach ( var buffer in ClusterBuffers() )
			context.BufferBarrier( buffer, ClusterReaders, 0, GpuStage.ComputeShader, GpuAccess.ShaderWrite );

		context.BufferBarrier( lightBuffer, GpuStage.Transfer, GpuAccess.TransferWrite, ClusterReaders, GpuAccess.ShaderRead );
		context.BufferBarrier( envMapBuffer, GpuStage.Transfer, GpuAccess.TransferWrite, ClusterReaders, GpuAccess.ShaderRead );
		context.BufferBarrier( decalBuffer, GpuStage.Transfer, GpuAccess.TransferWrite,
			GpuStage.ComputeShader | GpuStage.FragmentShader, GpuAccess.ShaderRead );
		context.BufferBarrier( decalExtraBuffer, GpuStage.Transfer, GpuAccess.TransferWrite,
			GpuStage.FragmentShader, GpuAccess.ShaderRead );

		// Publish the environment, shadow and lighting bindings before cluster culling reads them.
		context.WriteViewSet();

		// Grouped culling uses one thread per cluster. Each 4x4x4 workgroup spans two mask words.
		var scope = context.BeginGpuScope( "Light binning" );
		var nothing = DynamicCount == 0 && EnvMapCount == 0 && DecalCount == 0;
		if ( !nothing || !context.FillBuffer( clusterCounts, 0 ) ) context.Dispatch( cullingShader, ClusterCountX, ClusterCountY, ClusterCountZ );
		context.EndGpuScope( scope );

		foreach ( var buffer in ClusterBuffers() )
			context.BufferBarrier( buffer, GpuStage.ComputeShader, GpuAccess.ShaderWrite, ClusterReaders, GpuAccess.ShaderRead );
	}

	/// <summary>
	/// Vertex-lit geometry, pixel shaders, particles and volumetric fog read cluster lists.
	/// </summary>
	const GpuStage ClusterReaders = GpuStage.PreRasterizationShaders | GpuStage.FragmentShader | GpuStage.ComputeShader;

	GpuBuffer[] clusterBuffers;

	/// <summary>
	/// Culling output buffers; an array avoids iterator allocations.
	/// </summary>
	GpuBuffer[] ClusterBuffers() => clusterBuffers ??= [clusterCounts, clusterIndices];

	void EnsureResources()
	{
		cullingShader ??= RenderHost.Current.Device.MaterialFromShader( "shaders/passes/lighting/clustered_light_culling_cs.shader" );

		clusterCounts ??= new GpuBuffer<uint>( ClusterCount * 3, GpuBuffer.UsageFlags.Structured, "Borealis ClusterItemCounts" );
	}

	/// <summary>
	/// Power-of-two slots per cluster, capped at the item type's maximum.
	/// </summary>
	internal static int ClusterCapacity( int count, int max ) => count <= 0 ? 0 : Math.Min( max, (int)BitOperations.RoundUpToPowerOf2( (uint)count ) );

	/// <summary>
	/// Grow immediately when more indices are needed. Shrink at one-quarter capacity to avoid repeated reallocations.
	/// </summary>
	void SizeClusterIndices()
	{
		lightCapacity = ClusterCapacity( DynamicCount, MaxLightsPerCluster );
		envMapCapacity = ClusterCapacity( EnvMapCount, MaxEnvMapsPerCluster );
		decalCapacity = ClusterCapacity( DecalCount, MaxDecalsPerCluster );

		// One element at least: a buffer can't be empty, and an empty view still binds one
		var needed = Math.Max( ClusterCount * (lightCapacity + envMapCapacity + decalCapacity), 1 );
		if ( clusterIndices is not null && clusterIndices.ElementCount >= needed && clusterIndices.ElementCount / 4 < needed ) return;

		clusterIndices?.Dispose();
		clusterIndices = new GpuBuffer<uint>( needed, GpuBuffer.UsageFlags.Structured, "Borealis ClusterItemIndices" );
		clusterBuffers = null;
	}

	internal override void Dispose()
	{
		// Material.FromShader is shared with other renderers; do not destroy it.
		cullingShader = null;
		lightRing.Dispose();
		envMapRing.Dispose();
		decalRing.Dispose();
		decalExtraRing.Dispose();
		clusterCounts?.Dispose();
		clusterIndices?.Dispose();
		clusterCounts = clusterIndices = null;
		clusterBuffers = null;
	}
}
