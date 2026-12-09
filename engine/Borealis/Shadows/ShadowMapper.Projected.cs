using System.Runtime.InteropServices;

namespace Borealis.Shadows;

internal partial class ShadowMapper
{
	[StructLayout( LayoutKind.Sequential )]
	internal struct GPUProjectedShadow
	{
		public Matrix WorldToShadowMatrix;
		public int ShadowMapTextureIndex;
		public float InvShadowMapRes;
		public float ShadowHardness;
	}

	readonly List<GPUProjectedShadow> GPUProjectedShadows = new();

	internal uint FindOrCreateProjectedShadowMap( in ShadowLight light, float flScreenSize )
	{
		if ( flScreenSize < (Limits.SizeCullThreshold / 100.0f) )
		{
			Denied = ShadowDenial.TooSmall;
			return InvalidShadowIndex;
		}

		if ( GPUProjectedShadows.Count >= ProjectedShadowBufferSize )
		{
			Denied = ShadowDenial.Full;
			return InvalidShadowIndex;
		}

		var cacheEntry = GetOrCreateCacheEntry( light, isCube: false, flScreenSize );
		if ( Waits( light, cacheEntry ) )
			return InvalidShadowIndex;

		// Another view can release this map before the draw.
		if ( cacheEntry.ShadowMap is null )
			return InvalidShadowIndex;

		if ( ReusesLocalMap( cacheEntry, out var inFlight ) )
			return AddProjectedShadow( cacheEntry );

		var scaleBias = ClipToTexture;

		var shadowView = LocalView( light, cacheEntry, light.ConeOuter );

		var faces = 1;
		if ( DrawsCache( light, cacheEntry, inFlight ) )
		{
			faces = 2;
			var staticView = shadowView;
			ToCache( light, cacheEntry, ref staticView );
			Renderer.RenderShadowView( staticView );
		}

		ToMap( light, cacheEntry, ref shadowView );

		Matrix viewProjection = Renderer.RenderShadowView( shadowView );

		GPUProjectedShadow shadow;
		shadow.WorldToShadowMatrix = scaleBias * viewProjection.Transpose();
		shadow.ShadowMapTextureIndex = 0; // filled in by ResolveTextureIndices
		shadow.ShadowHardness = 1.0f + light.Hardness * 4.0f;
		shadow.InvShadowMapRes = 1.0f / (float)cacheEntry.ShadowMap.Resolution;

		cacheEntry.Projected = shadow;
		MarkLocalMapDrawn( cacheEntry, faces );

		return AddProjectedShadow( cacheEntry );
	}

	uint AddProjectedShadow( LightEntry cacheEntry )
	{
		// Apply the current bias even when the map is reused.
		var shadow = cacheEntry.Projected;
		shadow.WorldToShadowMatrix = WithCompareBias( shadow.WorldToShadowMatrix, cacheEntry.Bias );
		GPUProjectedShadows.Add( shadow );
		ProjectedShadowMaps.Add( cacheEntry.ShadowMap );
		SpotEntries.Add( cacheEntry );
		UseLocalMap( cacheEntry );
		return (uint)(GPUProjectedShadows.Count - 1);
	}
}
