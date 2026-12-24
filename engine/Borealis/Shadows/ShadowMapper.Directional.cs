using System.Runtime.InteropServices;

namespace Borealis.Shadows;

[StructLayout( LayoutKind.Sequential, Pack = 0 )]
internal unsafe struct GPUDirectionalLight
{
	public Vector4 Color;
	public Vector4 Direction;

	public Matrix WorldToShadowMatrices0;
	public Matrix WorldToShadowMatrices1;
	public Matrix WorldToShadowMatrices2;
	public Matrix WorldToShadowMatrices3;
	public fixed int ShadowMapIndex[4];
	public uint CascadeCount;
	public float InverseShadowMapSize;
	public uint ShadowMaskTextureIndex;

	/// <summary>
	/// Bit 0 <see cref="Enabled"/>; bits 1-4 which cascades drew nothing; above them the bindless index of the cascades'
	/// min/max tiles (<c>g_DirectionalLightFlags</c>). Native's struct has a bool here, which reads as just bit 0.
	/// </summary>
	public uint Flags;
	public fixed float CascadeHardness[4];
	public Vector4 CascadeSphere0;
	public Vector4 CascadeSphere1;
	public Vector4 CascadeSphere2;
	public Vector4 CascadeSphere3;

	public fixed float ShadowBias[4];

	/// <summary>
	/// Whether the sun lights the view.
	/// </summary>
	public bool Enabled
	{
		readonly get => (Flags & 1) != 0;
		set => Flags = value ? Flags | 1 : Flags & ~1u;
	}

	/// <summary>
	/// Mark cascades that drew nothing (a bit each), and the bindless index of their min/max tiles, 0 for none.
	/// </summary>
	public void SetCascadeFlags( uint emptyCascades, int tiles ) => Flags = (Flags & 1) | ((emptyCascades & 0xF) << 1) | ((uint)Math.Max( tiles, 0 ) << 5);

	public Span<Matrix> WorldToShadowMatrices => MemoryMarshal.CreateSpan( ref WorldToShadowMatrices0, 4 );
	public Span<Vector4> CascadeSpheres => MemoryMarshal.CreateSpan( ref CascadeSphere0, 4 );
};

internal partial class ShadowMapper
{
	GPUDirectionalLight GPUDirectionalLightData = new();

	/// <summary>
	/// The cascade set rendered this frame. Cascades are fit to one camera, so a later view this frame only
	/// reuses them if it's within the outer cascade of that camera and no bigger than it: cube faces, mirrors
	/// and VR eyes reuse the main view, while a probe bake that ran first never hijacks the main view.
	/// </summary>
	internal struct CascadeCache
	{
		/// <summary>
		/// The mapper that drew them, which forgets them if its frame is never submitted.
		/// </summary>
		public ShadowMapper Mapper;
		public ulong Frame;
		public object Light;
		public Vector3 CameraPosition;
		public float RadiusSquared;
		public float ViewportArea;
		public StaticFilter StaticFilter;
		public uint[] RenderTags, ExcludeTags;
		public ulong SubWorlds;
		public GPUDirectionalLight Data;
		public DistantMaps Distant;

		/// <summary>
		/// Drawn by a view before the lead it was fit to (<see cref="Lead"/>): another view takes them only when it's that view
		/// exactly (<see cref="Fit"/>), so they're what it would have drawn.
		/// </summary>
		public bool ForLead;
		public ShadowViewInfo Fit;

		/// <summary>
		/// Their views left out casters whose shadows miss <see cref="Fit"/>'s frustum (<see cref="ShadowReceivers"/>): only
		/// that view exactly takes them.
		/// </summary>
		public bool Culled;

		/// <summary>
		/// Their casters may be culled by <see cref="Fit"/>'s receiver masks too (<see cref="ShadowReceiverMasks"/>): its depth. Only that
		/// view and a refraction from its camera (<see cref="SameFrustum"/>) take them; the refraction sees the surfaces that depth holds
		/// under the translucent water, whose box the CPU marks.
		/// </summary>
		public bool Masked;
	}

	/// <summary>
	/// The view drawn after this one in its frame whose cascades this one draws and shades with instead of its own
	/// (<see cref="RenderView.CascadesFor"/>), when <see cref="HasLead"/>: that view then takes them as they are.
	/// </summary>
	internal ShadowViewInfo Lead;
	internal bool HasLead;

	/// <summary>
	/// Whether <paramref name="view"/> is the view <paramref name="fit"/> describes, in everything its cascades depend on.
	/// </summary>
	static bool SameView( in ShadowViewInfo fit, in ShadowViewInfo view )
		=> fit.ProjectionToView == view.ProjectionToView && fit.ViewToWorldRotation == view.ViewToWorldRotation
			&& fit.CameraPosition == view.CameraPosition && fit.ViewportSize == view.ViewportSize && SameCasters( fit, view )
			&& fit.RootState.Equals( view.RootState );

	/// <summary>
	/// Whether two views draw the same shadow casters: the same sub-worlds, render tags and exclude tags.
	/// </summary>
	static bool SameCasters( in ShadowViewInfo a, in ShadowViewInfo b )
		=> a.SubWorlds == b.SubWorlds && SameTags( a.RenderTags ?? [], b.RenderTags ?? [] ) && SameTags( a.ExcludeTags ?? [], b.ExcludeTags ?? [] );

	/// <summary>
	/// Whether <paramref name="view"/> can shade with the cascades of the lead drawn after it, which must have its casters: a
	/// UI-only tag filter would otherwise remove the world camera's shadows. A reflection leaves out the surface it mirrors in
	/// and the debug sub-worlds, whose shadows it can still take.
	/// </summary>
	static bool TakesLeadCasters( in ShadowViewInfo view, in ShadowViewInfo lead )
		=> view.RootState.Capture == lead.RootState.Capture && (view.IsReflection
			? (view.SubWorlds & ~lead.SubWorlds) == 0 && SameTags( view.RenderTags ?? [], lead.RenderTags ?? [] )
			: SameCasters( view, lead ));

	/// <summary>
	/// Whether a view clipped by a plane (a refraction, <see cref="ShadowViewInfo.SharesCascades"/>) sees within
	/// <paramref name="fit"/>'s frustum: the same camera, field of view and aspect, so the same sides, its clip plane only
	/// cutting in. Cascades that left out casters whose shadows miss <paramref name="fit"/>'s pixels shade its pixels too.
	/// </summary>
	static bool SameFrustum( in ShadowViewInfo fit, in ShadowViewInfo view )
		=> view.SharesCascades && fit.CameraPosition == view.CameraPosition && fit.ViewToWorldRotation == view.ViewToWorldRotation
			&& fit.RootState.FieldOfView == view.RootState.FieldOfView && SameAspect( fit.ViewportSize, view.ViewportSize );

	/// <summary>
	/// Whether two viewports have the same aspect, as a downsampled capture keeps its view's: truncating each side to whole
	/// pixels moves it by less than a pixel, so the aspect's cross term is off by less than the larger dimension.
	/// </summary>
	static bool SameAspect( Vector2 a, Vector2 b )
	{
		var cross = MathF.Abs( a.x * b.y - b.x * a.y );
		var largest = MathF.Max( MathF.Max( a.x, a.y ), MathF.Max( b.x, b.y ) );
		return cross <= largest;
	}

	/// <summary>
	/// Sun cascades cull casters, and the last picks LODs, by the cascade's own texel size instead of the main view's
	/// screen. Off: as native, by the main view.
	/// </summary>
	internal static bool TexelSizedCascades { get; set; } = true;

	/// <summary>
	/// Sun cascades leave out casters whose shadows, swept the way the light travels, miss the camera's frustum within the
	/// cascade's sphere (<see cref="ShadowReceivers"/>). Off: they draw every caster in their box. Cascades drawn this way go
	/// only to the view they were fit to (<c>-all-cascade-casters</c> turns it off).
	/// </summary>
	internal static bool CullsByReceivers { get; set; } = !Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-all-cascade-casters", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// How far towards the sun from its receivers a caster still counts, in world units: a cliff or tower far over the camera.
	/// The maps are reverse-Z float depth, so receivers, far from the sun's side, keep their precision.
	/// </summary>
	const float CasterDistance = 131072f;

	/// <summary>
	/// The depth range <c>Light.ShadowBias</c> is a fraction of, past the map's width: a map's bias stays the same distance in
	/// the world whatever range it's drawn with.
	/// </summary>
	const float BiasDepthRange = 4096f;

	/// <summary>
	/// How far past the frustum and spheres, in the cascade's texels, a caster's shadow still counts: the filter's reach and
	/// the receivers' normal offset, with room to spare.
	/// </summary>
	const float ReceiverMarginTexels = 12.0f;

	/// <summary>
	/// Lit shaders read each cascade's min/max depth tiles before the sun's shadow filter, and skip it where the receiver is
	/// nearer the sun than every caster the filter reaches or behind all of them: the filter's own answer there. Off by
	/// default: a lit slope's own depth varies across a tile by more than the bias, so few receivers pass. Cascades that
	/// drew nothing are flagged either way.
	/// </summary>
	internal static bool CascadeTiles { get; set; }

	/// <summary>
	/// Lab experiment (<c>borealislab -freeze-far-cascade</c>): the last cascade is drawn once into a cache, then each frame
	/// is that cache copied in, with no casters drawn on top. Only for a camera that doesn't move: its fit is kept too.
	/// </summary>
	internal static bool FreezeFarCascade { get; set; }

	/// <summary>
	/// <see cref="FreezeFarCascade"/>: draw the cache again on the next frame, for another view (the current host's device's).
	/// </summary>
	internal static void ForgetFrozenFar()
	{
		if ( ShadowCache.OfCurrent is { } cache ) cache.FrozenFarView = default;
	}

	/// <summary>
	/// <see cref="FreezeFarCascade"/>: draw the cache the first time, and turn the cascade's view into a copy of it.
	/// </summary>
	void FreezeFar( ref ShadowViewDesc view )
	{
		if ( cache.FrozenFarMap is null || cache.FrozenFarMap.Resolution != view.Resolution )
		{
			cache.FrozenFarMap?.Dispose();
			cache.FrozenFarMap = new ShadowMap( cache.Device, view.Resolution, false, TextureFormat.D32 );
			cache.FrozenFarView = default;
		}

		var (name, target) = (view.Name, view.Target);
		if ( cache.FrozenFarView.Target is null )
		{
			cache.FrozenFarView = view;
			cache.FrozenFarView.Name = "CSM Far Cache";
			cache.FrozenFarView.Target = cache.FrozenFarMap;
			Renderer.RenderShadowView( cache.FrozenFarView );
		}

		view = cache.FrozenFarView;
		view.Name = name;
		view.Target = target;
		view.CachedStatic = cache.FrozenFarMap;
		view.StaticFilter = StaticFilter.Nothing;
	}

	/// <summary>
	/// <see cref="ShadowCache.ForgetStaleCascades"/> for the current host's device, in its frame.
	/// </summary>
	internal static void ForgetStaleCascades() => ShadowCache.OfCurrent?.ForgetStaleCascades( RenderHost.Current.FrameCount );

	// Near Far frustum corners in clip space
	private static readonly Vector4[] Corners =
	[
		new( -1, -1, 1, 1 ), // tl
		new( -1,  1, 1, 1 ), // bl
		new(  1,  1, 1, 1 ), // br
		new(  1, -1, 1, 1 ), // tr
		new( -1, -1, 0, 1 ), // far tl
		new( -1,  1, 0, 1 ), // far bl
		new(  1,  1, 0, 1 ), // far br
		new(  1, -1, 0, 1 ), // far tr
	];

	private static readonly string[] CascadeNames = ["CSM Cascade 0", "CSM Cascade 1", "CSM Cascade 2", "CSM Cascade 3"];

	internal static float CalculateCascadeHardness( float shadowHardness, float cascadeScale, int shadowFilter )
	{
		float hardness = Math.Clamp( shadowHardness, 0.0f, 1.0f );
		float filterRadius = shadowFilter switch
		{
			<= 1 => 1.5f,
			2 => 3.0f,
			_ => 4.5f
		};

		// Preserve the softness control when a cascade's world-space kernel becomes
		// smaller than a texel. A constant cap makes every hardness setting identical
		// in distant cascades. The fallback spans the full kernel at 0 and one texel at 1.
		float maximumHardness = 1.0f + hardness * (filterRadius - 1.0f);
		return Math.Min( (1.0f + hardness * 4.0f) * cascadeScale, maximumHardness );
	}

	/// <summary>
	/// Calculates normalized [0,1] split distances for cascade shadow maps.
	/// Cascade 0 is fixed to firstCascadeSize world units from the near plane.
	/// Cascades 1+ use a logarithmic/uniform blend (PSSM) from firstCascadeSize to far.
	/// </summary>
	public static void CalculateSplitDistances( Span<float> splits, int numCascades, float near, float far, float lambda = 0.91f )
	{
		float subNear = 1.0f;
		float subRange = far - subNear;
		float subRatio = far / MathF.Max( subNear, 1.0f );

		for ( int i = 0; i < numCascades; i++ )
		{
			float p = (i + 1f) / numCascades;
			float logSplit = subNear * MathF.Pow( subRatio, p );
			float uniformSplit = subNear + subRange * p;
			float d = lambda * (logSplit - uniformSplit) + uniformSplit;
			splits[i] = Math.Clamp( d / far, 0.0f, 1.0f );
		}
	}

	struct Cascade
	{
		public Vector3 Origin;
		public Angles Angles;
		public float Near;
		public float Far;
		public float Width;
		public float Height;
		public Vector3 SphereCenter;
		public float SphereRadius;
	}

	/// <summary>
	/// Intersect the frustum diagonal with a sphere offset along the view axis by p, where p depends on the field of view. Its radius is 1 - p.
	/// Reference: Valient, "The Rendering Technology of Killzone 2", GDC 2009
	/// https://www.guerrilla-games.com/media/News/Files/GDC09_Valient_Rendering_Technology_Of_Killzone_2_Extended_Presenter_Notes.pdf
	/// </summary>
	static float CalculateFarPlaneScale( float fov, float diagonalRatio )
	{
		const float shadowFadeRange = 0.1f;

		// A narrower field of view moves the sphere farther along the view axis.
		float maxOffset = (1.0f - shadowFadeRange) * 0.5f;
		float p = maxOffset * Math.Clamp( 1.0f - fov / 180.0f, 0.0f, 1.0f );
		float r = 1.0f - p;
		float c2 = diagonalRatio * diagonalRatio;

		// Solve ray-sphere intersection: ray from origin along frustum diagonal,
		// sphere centered at (p, 0, 0) with radius r.
		// (x - p)² + (sqrt(c² - 1) * x)² = r²  →  c²x² - 2px + p² - r² = 0
		return (MathF.Sqrt( -c2 * p * p + c2 * r * r + p * p ) + p) / c2;
	}

	/// <summary>
	/// Fit each cascade in view space to keep its radius and texel spacing stable. Texel snapping uses the shadow camera's world position.
	/// </summary>
	static int GetCascades( Span<Cascade> result, in ShadowViewInfo view, Rotation rotation, int numCascades, float NearClip, float FarClip, float lambda, int shadowmapSize, out float fittedDistance )
	{
		Span<Vector3> viewFrustumCorners = stackalloc Vector3[8];
		for ( int i = 0; i < 8; i++ )
		{
			var corner = System.Numerics.Vector4.Transform( Corners[i], view.ProjectionToView );
			viewFrustumCorners[i] = new Vector3( corner.X, corner.Y, corner.Z ) / corner.W;
		}

		// Camera forward from the near plane's normal. Near center to far center gives NaN when the far corners
		// are the ones at infinity, and tilts off the axis when the projection is asymmetric.
		Vector3 nearCenter = (viewFrustumCorners[0] + viewFrustumCorners[1] + viewFrustumCorners[2] + viewFrustumCorners[3]) * 0.25f;
		Vector3 camForward = Vector3.Cross( viewFrustumCorners[3] - viewFrustumCorners[0], viewFrustumCorners[1] - viewFrustumCorners[0] ).Normal;
		if ( Vector3.Dot( camForward, nearCenter ) < 0 )
			camForward = -camForward;

		float cameraNearDepth = Vector3.Dot( camForward, nearCenter );

		// Infinite-far stereo projections have w = 0 at the far corners. Extend their near-plane rays to the shadow distance.
		if ( !float.IsFinite( viewFrustumCorners[4].LengthSquared ) )
		{
			for ( int i = 0; i < 4; i++ )
				viewFrustumCorners[i + 4] = viewFrustumCorners[i] * (FarClip / cameraNearDepth);
		}

		Vector3 farCenter = (viewFrustumCorners[4] + viewFrustumCorners[5] + viewFrustumCorners[6] + viewFrustumCorners[7]) * 0.25f;
		float cameraFarDepth = Vector3.Dot( camForward, farCenter );
		float cameraDepthRange = cameraFarDepth - cameraNearDepth;

		float diagonalRatio = viewFrustumCorners[4].Length / cameraFarDepth;
		float fov = 2.0f * MathF.Atan2( (viewFrustumCorners[0] - viewFrustumCorners[1]).Length * 0.5f, cameraNearDepth ) * (180.0f / MathF.PI);
		FarClip *= CalculateFarPlaneScale( fov, diagonalRatio );
		fittedDistance = FarClip;

		Span<float> splitDistances = stackalloc float[numCascades];
		CalculateSplitDistances( splitDistances, numCascades, NearClip, FarClip, lambda );

		// Interpolate at constant view-space depths, as in Unreal's GetShadowSplitBoundsDepthRange.
		float tNear = (NearClip - cameraNearDepth) / cameraDepthRange;
		float tFar = (FarClip - cameraNearDepth) / cameraDepthRange;

		for ( int i = 0; i < 4; i++ )
		{
			var origNear = viewFrustumCorners[i];
			var origFar = viewFrustumCorners[i + 4];
			viewFrustumCorners[i] = Vector3.Lerp( origNear, origFar, tNear );
			viewFrustumCorners[i + 4] = Vector3.Lerp( origNear, origFar, tFar );
		}

		int count = Math.Min( numCascades, result.Length );

		Span<Vector3> splitFrustumCorners = stackalloc Vector3[8];
		for ( int cascade = 0; cascade < count; cascade++ )
		{
			var splitNear = cascade == 0 ? 0 : splitDistances[cascade - 1];
			var splitFar = splitDistances[cascade];

			for ( int k = 0; k < 4; k++ )
			{
				splitFrustumCorners[k] = Vector3.Lerp( viewFrustumCorners[k], viewFrustumCorners[k + 4], splitNear );
				splitFrustumCorners[k + 4] = Vector3.Lerp( viewFrustumCorners[k], viewFrustumCorners[k + 4], splitFar );
			}

			Vector3 splitFrustumCenter = Vector3.Zero;
			for ( int l = 0; l < 8; l++ )
				splitFrustumCenter += splitFrustumCorners[l];
			splitFrustumCenter /= 8;

			float frustumRadius = 0.0f;
			for ( int l = 0; l < 8; l++ )
				frustumRadius = Math.Max( frustumRadius, (splitFrustumCorners[l] - splitFrustumCenter).LengthSquared );
			frustumRadius = MathF.Ceiling( MathF.Sqrt( frustumRadius ) * 16.0f ) / 16.0f;

			Vector3 sphereCenter = ViewToWorld( splitFrustumCenter, view );

			Vector3 lightForward = rotation.Forward;

			// Include off-screen casters between the light and the bounding sphere.
			Vector3 cascadeOrigin = sphereCenter - lightForward * (frustumRadius + CasterDistance);

			cascadeOrigin = SnapToTexel( cascadeOrigin, rotation.Right, rotation.Up, lightForward, frustumRadius, shadowmapSize );

			result[cascade] = new Cascade
			{
				Origin = cascadeOrigin,
				Angles = rotation.Angles(),
				Near = 0f,
				Far = frustumRadius * 2f + CasterDistance,
				Width = frustumRadius * 2f,
				Height = frustumRadius * 2f,
				SphereCenter = sphereCenter,
				SphereRadius = frustumRadius
			};
		}

		return count;
	}

	/// <summary>
	/// <paramref name="bias"/>, a fraction of <see cref="BiasDepthRange"/> past the <paramref name="first"/> map's width, in the
	/// depth range of <paramref name="map"/>.
	/// </summary>
	static float DepthBias( float bias, in Cascade first, in Cascade map ) => bias * (first.Width + BiasDepthRange) / map.Far;

	static Vector3 ViewToWorld( Vector3 position, in ShadowViewInfo view )
		=> (Vector3)System.Numerics.Vector3.TransformNormal( position, view.ViewToWorldRotation ) + view.CameraPosition;

	/// <summary>
	/// Snap the shadow camera in the light plane to prevent shimmer as the view moves.
	/// </summary>
	static Vector3 SnapToTexel( Vector3 position, Vector3 lightRight, Vector3 lightUp, Vector3 lightForward, float frustumRadius, int shadowmapSize )
	{
		float worldUnitsPerTexel = (frustumRadius * 2.0f) / shadowmapSize;

		float x = Vector3.Dot( position, lightRight );
		float y = Vector3.Dot( position, lightUp );
		float z = Vector3.Dot( position, lightForward );

		float snappedX = MathF.Floor( x / worldUnitsPerTexel ) * worldUnitsPerTexel;
		float snappedY = MathF.Floor( y / worldUnitsPerTexel ) * worldUnitsPerTexel;

		// Reconstruct from light-space coordinates to avoid accumulating offset errors.
		return lightRight * snappedX + lightUp * snappedY + lightForward * z;
	}

	/// <summary>
	/// A capture face's cascade resolution: four texels a pixel of its larger side, from 512 by doublings, at most <paramref name="most"/>.
	/// </summary>
	internal static int CaptureCascadeResolution( Vector2 viewport, int most )
	{
		var side = (int)MathF.Max( viewport.x, viewport.y );
		var size = 512;
		while ( size < side * 4 && size < most ) size *= 2;
		return Math.Min( size, most );
	}

	/// <summary>
	/// Find or create shadow maps for a directional light (CSM), fit to the current <see cref="View"/>.
	/// </summary>
	internal unsafe void FindOrCreateDirectionalShadowMaps( in ShadowLight light )
	{
		if ( !light.ShadowsEnabled )
			return;

		int numCascades = Math.Min( light.Cascades, Limits.MaxCascades );
		float farClip = Limits.CascadeDistance;
		int shadowmapSize = Limits.MaxCascadeResolution;
		float splitRatio = light.CascadeSplitRatio;

		// Baked lights exclude static objects from shadow maps, their static shadows come from lightmaps
		var staticFilter = light.Baked ? StaticFilter.NoStatic : StaticFilter.Any;

		GPUDirectionalLight gpuShadowData = new();
		// Skyboxes still receive the directional lighting set by DoDirectionalLight.
		if ( View.IsSkybox )
			return;

		// The cascades face the way the light travels
		var rotation = light.Direction.EulerAngles.ToRotation();
		Span<Cascade> cascades = stackalloc Cascade[numCascades];

		// Fit to the lead view drawn after this one when there is one, as a later view takes another's: when this one is no
		// bigger and within the lead's outer cascade. Else fit to this view.
		var leading = false;
		if ( HasLead && View.ViewportSize.x * View.ViewportSize.y <= Lead.ViewportSize.x * Lead.ViewportSize.y && TakesLeadCasters( View, Lead ) )
		{
			var leadCount = GetCascades( cascades, Lead, rotation, numCascades, 1.0f, farClip, splitRatio, shadowmapSize, out _ );
			var outer = leadCount > 0 ? cascades[leadCount - 1].SphereRadius : 0f;
			leading = View.CameraPosition.DistanceSquared( Lead.CameraPosition ) <= outer * outer;
		}

		// A mirrored camera's own cascades are no use to any other view, so it draws them only when asked to
		if ( View.NoShadows && !leading )
			return;

		ref readonly var fit = ref leading ? ref Lead : ref View;

		// Target four shadow texels per capture pixel, up to the configured maximum.
		if ( fit.RootState.Capture ) shadowmapSize = CaptureCascadeResolution( fit.ViewportSize, shadowmapSize );

		float viewportArea = fit.ViewportSize.x * fit.ViewportSize.y;
		var cameraPosition = fit.CameraPosition;

		// Cascades fit to a mirrored camera are neither another view's nor shared. Cascades drawn for a lead go only to that view
		if ( !fit.IsReflection && cache.LastCascades.Frame == FrameCount && cache.LastCascades.Light == light.Key && viewportArea <= cache.LastCascades.ViewportArea
			&& !(cache.LastCascades.Mapper is { InFlight: true } drawing && drawing != this)
			&& cache.LastCascades.StaticFilter == staticFilter
			&& SameTags( cache.LastCascades.RenderTags, fit.RenderTags ?? [] ) && (fit.SharesCascades || SameTags( cache.LastCascades.ExcludeTags, fit.ExcludeTags ?? [] ))
			&& (cache.LastCascades.SubWorlds == fit.SubWorlds || fit.SharesCascades && (fit.SubWorlds & ~cache.LastCascades.SubWorlds) == 0)
			&& cameraPosition.DistanceSquared( cache.LastCascades.CameraPosition ) <= cache.LastCascades.RadiusSquared
			&& (!cache.LastCascades.ForLead || SameView( cache.LastCascades.Fit, fit ))
			&& (!cache.LastCascades.Culled || SameView( cache.LastCascades.Fit, fit ) || SameFrustum( cache.LastCascades.Fit, fit ))
			&& (!cache.LastCascades.Masked || SameView( cache.LastCascades.Fit, fit ) || SameFrustum( cache.LastCascades.Fit, fit )) )
		{
			// Once the lead consumes its cascades, subsequent views may share them.
			if ( !leading ) cache.LastCascades.ForLead = false;

			gpuShadowData = cache.LastCascades.Data;
			distant = cache.LastCascades.Distant;

			CascadeShadowMapCount = (int)gpuShadowData.CascadeCount;
			for ( int i = 0; i < CascadeShadowMapCount; i++ )
				CascadeShadowMaps[i] = cache.LastCascadeMaps[i];

			GPUDirectionalLightData = gpuShadowData;
			return;
		}

		int cascadeCount = GetCascades( cascades, fit, rotation, numCascades, 1.0f, farClip, splitRatio, shadowmapSize, out var fittedDistance );
		cascades = cascades[..cascadeCount];
		float baseHardness = 1.0f + light.Hardness * 4.0f;

		// The last of several from the camera's cache, unless this view's camera is a mirror's
		FarCascade far = null;
		var farFit = default( FarFit );
		var extend = !light.Baked && Limits.DistantShadowDistance > farClip;
		if ( FarCascadeCache && !FreezeFarCascade && cascadeCount > 1 && !fit.IsReflection && fit.Camera is not null )
		{
			far = FarCascadeFor( fit.Camera, shadowmapSize );
			FarCacheMap = far.Cache;
			cascades[^1] = FitFarCascade( far, fit, light, staticFilter, new RenderWorldChanges( light.StaticChanges, light.SettledChanges ), extend ? farClip : fittedDistance, extend, out farFit );
		}

		var culled = CullsByReceivers && !leading && !fit.IsReflection && !FreezeFarCascade;

		for ( int i = 0; i < cascades.Length; i++ )
		{
			var cascade = cascades[i];
			var rt = Renderer.GetCascadeTarget( i, shadowmapSize );

			var shadowView = new ShadowViewDesc
			{
				Name = CascadeNames[i],
				Position = cascade.Origin,
				Rotation = rotation,
				Orthographic = true,
				ZNear = cascade.Near,
				ZFar = cascade.Far,
				Width = cascade.Width,
				Height = cascade.Height,
				Resolution = shadowmapSize,
				Target = rt,
				Root = leading ? fit.Root : null,
				StaticFilter = staticFilter,
				DepthBias = Limits.DepthBias,
				SlopeScaledDepthBias = Limits.SlopeScale,

				// Casters too small for the cascade's texels are culled by them, not by the main view's screen. The last of
				// several picks LODs by them too; the near ones keep the LODs the camera sees, which they're close to
				TexelSized = TexelSizedCascades,
				TexelLods = TexelSizedCascades && i == cascades.Length - 1 && i > 0,
			};

			if ( FreezeFarCascade && i > 0 && i == cascades.Length - 1 ) FreezeFar( ref shadowView );
			if ( far is not null && i == cascades.Length - 1 ) RenderFarCascade( far, ref shadowView, farFit, light.Baked );

			// Drawn for this view's pixels alone, a cascade leaves out casters whose shadows miss them. Not a lead's, which shade
			// this view too, nor a frozen far cascade's cache. The far cascade's own cache, drawn above, keeps them all
			if ( culled )
			{
				var before = i > 0 ? cascades[i - 1] : cascade;
				shadowView.Receivers = ShadowReceivers.For( fit, rotation.Forward, cascade.SphereCenter, cascade.SphereRadius, before.SphereCenter, before.SphereRadius,
					ReceiverMarginTexels * cascade.Width / shadowmapSize );
				shadowView.HasReceivers = true;
			}

			Matrix viewProjection = Renderer.RenderShadowView( shadowView );

			Matrix texScaleBiasMat = ClipToTexture;
			gpuShadowData.WorldToShadowMatrices[i] = viewProjection * texScaleBiasMat.Transpose();
			gpuShadowData.ShadowMapIndex[i] = 0; // filled in by ResolveTextureIndices
			CascadeShadowMaps[i] = rt;
			if ( !fit.IsReflection ) cache.LastCascadeMaps[i] = rt;

			// Bound the world-space kernel scaling without clamping away the hardness control.
			gpuShadowData.CascadeHardness[i] = i == 0 ? baseHardness
				: CalculateCascadeHardness( light.Hardness, cascade.Width / cascades[0].Width, ShadowFilter );

			// Inset inner cascade selection spheres so PCF taps stay inside the rendered map.
			float pcfMarginTexels = 4.0f;
			float pcfMarginFraction = pcfMarginTexels * 2.0f / shadowmapSize;
			float selectionRadius = (i < cascades.Length - 1)
				? cascade.SphereRadius * (1.0f - pcfMarginFraction)
				: cascade.SphereRadius;
			gpuShadowData.CascadeSpheres[i] = new Vector4( cascade.SphereCenter, selectionRadius * selectionRadius );

			// Keep world-space depth bias proportional to texel size across cascades.
			float biasScale = cascade.Width / cascades[0].Width;
			gpuShadowData.ShadowBias[i] = DepthBias( light.Bias * biasScale, cascades[0], cascade );
		}

		// Fit after drawing the far cascade. Each fit reuses the scratch list of dirty regions.
		if ( far is not null && extend )
			distant = PrepareDistantMaps( fit, light, leading, shadowmapSize );

		CascadeShadowMapCount = cascadeCount;

		gpuShadowData.CascadeCount = (uint)cascadeCount;
		gpuShadowData.InverseShadowMapSize = 1.0f / shadowmapSize;

		float outerRadius = cascadeCount > 0 ? cascades[cascadeCount - 1].SphereRadius : 0f;
		if ( !fit.IsReflection ) cache.LastCascades = new CascadeCache
		{
			Mapper = this,
			Frame = FrameCount,
			Light = light.Key,
			CameraPosition = cameraPosition,
			RadiusSquared = outerRadius * outerRadius,
			ViewportArea = viewportArea,
			StaticFilter = staticFilter,
			RenderTags = fit.RenderTags ?? [],
			ExcludeTags = fit.ExcludeTags ?? [],
			SubWorlds = fit.SubWorlds,
			Data = gpuShadowData,
			Distant = distant,
			ForLead = leading,
			Fit = fit,
			Culled = culled,
			Masked = culled && ShadowReceiverMasks.Enabled,
		};

		GPUDirectionalLightData = gpuShadowData;
	}
}
