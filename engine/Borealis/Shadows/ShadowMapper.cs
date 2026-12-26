using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Shadows;

/// <summary>
/// Chooses shadow maps, update schedules and cascade fits for a view, and prepares the lighting shader data.
/// <see cref="Renderer"/> draws each shadow view.
/// </summary>
internal partial class ShadowMapper
{
	/// <summary>
	/// A mapper for <paramref name="owner"/> (its render system), drawing into <paramref name="host"/>'s device's shared
	/// maps. Without them, the current host's, for itself.
	/// </summary>
	internal ShadowMapper( RenderHost host = null, object owner = null )
	{
		Host = host ?? RenderHost.Current;
		Owner = owner ?? this;
		cache = Host.Device.ShadowCache;
		cache.Join( Owner );
		Limits = ShadowLimits.Of( Host.Shadows );
	}

	/// <summary>
	/// The host's shadow settings as this view began (<see cref="InitForView(ulong)"/>).
	/// </summary>
	internal ShadowLimits Limits { get; private set; }

	/// <summary>
	/// The host whose settings and frames it goes by.
	/// </summary>
	internal RenderHost Host { get; }

	/// <summary>
	/// What it draws for, a render system: the maps it used stay in <see cref="Cache"/> until every one that used them has left
	/// (<see cref="Leave"/>).
	/// </summary>
	internal object Owner { get; }

	readonly ShadowCache cache;

	/// <summary>
	/// The maps it shares with its device's other mappers.
	/// </summary>
	internal ShadowCache Cache => cache;

	/// <summary>Release maps used only by this owner.</summary>
	internal void Leave() => cache.Leave( Owner );

	internal int ShadowFilter => Limits.Filter;
	internal bool LocalShadowsEnabled => Limits.LocalEnabled;

	/// <summary>
	/// The host frame the view is in (<see cref="InitForView(ulong)"/>); the host's own count before the first.
	/// </summary>
	ulong FrameCount => frame != 0 ? frame : Host.FrameCount;

	ulong frame;

	internal const uint InvalidShadowIndex = 0xFFFFFFFF;

	internal const int ProjectedShadowBufferSize = 512;
	internal const int ProjectedCubeShadowBufferSize = 256;

	const int ResolutionShrinkFrames = 4;
	const float ResolutionShrinkFraction = 0.8f;

	int ShadowsAllocated { get; set; }

	/// <summary>
	/// Renders the shadow views this mapper asks for.
	/// </summary>
	internal IShadowRenderer Renderer { get; set; }

	/// <summary>
	/// The view the shadows are for - set before asking for any.
	/// </summary>
	internal ShadowViewInfo View;

	/// <summary>
	/// Whether the view's shadows are a cube capture's (<see cref="RenderView.Capture"/>), which leaves casters out that other
	/// views keep (<see cref="RenderObject.HiddenInCaptures"/>, <see cref="RenderObject.Overlay"/>): a local light's maps for
	/// captures are kept apart from its maps for other views.
	/// </summary>
	internal bool ForCapture { get; set; }

	/// <summary>
	/// The shadow map behind each entry in <see cref="GPUProjectedShadows"/>, <see cref="GPUProjectedCubeShadows"/>
	/// and the sun's cascades, so their bindless indices can be filled in once the textures exist
	/// (<see cref="ResolveTextureIndices"/>).
	/// </summary>
	readonly List<ShadowMap> ProjectedShadowMaps = new();
	readonly List<ShadowMap> ProjectedCubeShadowMaps = new();
	readonly ShadowMap[] CascadeShadowMaps = new ShadowMap[4];
	int CascadeShadowMapCount;

	/// <summary>
	/// The cache entry behind each spot shadow, then each point shadow, of this view - for the shadow map debug view.
	/// </summary>
	readonly List<LightEntry> SpotEntries = new();
	readonly List<LightEntry> PointEntries = new();

	/// <summary>
	/// The cache entries this view drew, which aren't drawn until its frame is submitted (<see cref="Abandon"/>).
	/// </summary>
	readonly List<LightEntry> Drawn = new();

	/// <summary>
	/// This view's cascades.
	/// </summary>
	internal ReadOnlySpan<ShadowMap> Cascades => CascadeShadowMaps.AsSpan( 0, CascadeShadowMapCount );

	/// <summary>
	/// This view's spot light shadows' cache entries, in <see cref="ProjectedShadowData"/> order.
	/// </summary>
	internal List<LightEntry> SpotShadows => SpotEntries;

	/// <summary>
	/// This view's point light shadows' cache entries, in <see cref="ProjectedCubeShadowData"/> order.
	/// </summary>
	internal List<LightEntry> PointShadows => PointEntries;

	/// <summary>
	/// Start a view in host frame <paramref name="frame"/>: evict stale shadow maps, and clear the last view's shadows. The
	/// frame is the view's render system's (<see cref="RenderSystem.HostFrame"/>), which a 3D skybox prepared on a job worker
	/// takes from the view it's drawn for.
	/// </summary>
	internal void InitForView( ulong frame )
	{
		this.frame = frame;
		Limits = ShadowLimits.Of( Host.Shadows );
		cache.Update( frame, Limits.MaxUpdatesPerFrame, Limits.MaxResolution, Limits.MaxResidentMegabytes * 1024L * 1024 );

		GPUProjectedShadows.Clear();
		GPUProjectedCubeShadows.Clear();
		ProjectedShadowMaps.Clear();
		ProjectedCubeShadowMaps.Clear();
		SpotEntries.Clear();
		PointEntries.Clear();
		Drawn.Clear();
		CascadeShadowMapCount = 0;
		FarCacheMap = null;
		distant = default;
		GPUDirectionalLightData.CascadeCount = 0;
		GPUDirectionalLightData.Flags = 0;
		GPUDirectionalLightData.ShadowMaskTextureIndex = 0;
		ShadowsAllocated = 0;
	}

	/// <summary>
	/// Whether this view's frame chose its shadow maps and hasn't been submitted yet. A child view rendered meanwhile, from the
	/// middle of its recording, is submitted before it, so it can't use the maps this frame draws (<see cref="DrawnInFlight"/>).
	/// </summary>
	internal bool InFlight;

	/// <summary>
	/// Whether another view's frame, not submitted yet, drew this map this frame: this one draws it again, into the same texture,
	/// at the same resolution, so the other's commands keep theirs.
	/// </summary>
	bool DrawnInFlight( LightEntry entry ) => entry.RenderedFrame == FrameCount && entry.DrawnBy is { InFlight: true } by && by != this;

	/// <summary>
	/// The view's frame was never submitted: the maps it drew, and the static caches it drew into them, were never drawn
	/// after all. They're drawn again the next time they're used, and nothing reuses its cascades.
	/// </summary>
	internal void Abandon()
	{
		InFlight = false;
		foreach ( var entry in Drawn )
		{
			// Never drawn: what it counted against the budget goes back
			cache.Spend( -entry.Charged.Faces, -entry.Charged.Texels );
			entry.Charged = default;
			entry.RenderedFrame = 0;
			if ( entry.StaticRenderedFrame != FrameCount ) continue;

			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.StaticCache = null;
			entry.StaticRenderedFrame = 0;
		}

		Drawn.Clear();
		if ( cache.LastCascades.Mapper == this ) cache.LastCascades = default;
		AbandonFarCascades();
	}

	/// <summary>
	/// Fill in each shadow's bindless texture index, creating any textures that don't exist yet. Before the
	/// shadow data goes to the GPU.
	/// </summary>
	internal unsafe void ResolveTextureIndices()
	{
		var projected = CollectionsMarshal.AsSpan( GPUProjectedShadows );
		for ( int i = 0; i < projected.Length; i++ )
			projected[i].ShadowMapTextureIndex = ProjectedShadowMaps[i].Texture.BindlessIndex;

		var cubes = CollectionsMarshal.AsSpan( GPUProjectedCubeShadows );
		for ( int i = 0; i < cubes.Length; i++ )
			cubes[i].ShadowMapTextureCubeIndex = (uint)ProjectedCubeShadowMaps[i].Texture.BindlessIndex;

		for ( int i = 0; i < CascadeShadowMapCount; i++ )
			GPUDirectionalLightData.ShadowMapIndex[i] = CascadeShadowMaps[i].Texture.BindlessIndex;
	}

	/// <summary>
	/// This view's spot light shadows, as the <c>ProjectedShadows</c> buffer holds them.
	/// </summary>
	internal ReadOnlySpan<GPUProjectedShadow> ProjectedShadowData => CollectionsMarshal.AsSpan( GPUProjectedShadows );

	/// <summary>
	/// This view's point light shadows, as the <c>ProjectedCubeShadows</c> buffer holds them.
	/// </summary>
	internal ReadOnlySpan<GPUProjectedCubeShadow> ProjectedCubeShadowData => CollectionsMarshal.AsSpan( GPUProjectedCubeShadows );

	/// <summary>
	/// The sun and its cascades, as <c>DirectionalLightCB</c> holds them.
	/// </summary>
	internal ref GPUDirectionalLight DirectionalLightData => ref GPUDirectionalLightData;

	public class LightEntry
	{
		/// <summary>
		/// The light this is for, held weakly like the <see cref="ShadowCache.Lights"/> key.
		/// </summary>
		internal WeakReference<object> Light;

		/// <summary>
		/// The render systems that drew it (<see cref="Owner"/>): it's freed once they've all left the cache.
		/// </summary>
		internal readonly List<object> Users = new( 1 );

		public float LastFrame;

		/// <summary>
		/// The light's static casters, but a baked light's, and the casters settled when it was drawn
		/// (<see cref="SettledCasters"/>): copied into <see cref="ShadowMap"/> each update, which draws the rest on top.
		/// </summary>
		public ShadowMap StaticCache;
		public ShadowMap ShadowMap;
		public float ScreenSize;
		public int CurrentResolution;
		internal float RequestedSize;
		internal int UndersizedFrames;
		public bool IsCube;
		public string DebugName;
		public int CachedTransformVersion;

		/// <summary>
		/// The <see cref="SettledCasters"/> stamp the light last moved or changed shape at: once it's old enough to count as
		/// settled, the light keeps a static cache like a static one (<see cref="CachesStatic"/>).
		/// </summary>
		public ulong MovedStamp;

		// Last observed light settings for the debug overlay.
		public ShadowLightType Type;
		public Vector3 Position;
		public float Radius;
		public float Bias;
		public float ConeOuter;

		// Shadow maps don't depend on the camera: rendered at most once per engine frame, shared by every view that
		// frame (cube faces, mirrors, VR eyes), and time sliced across frames. 0 = never rendered, must render.
		public ulong RenderedFrame;
		public ulong UsedFrame;

		/// <summary>
		/// The frame <see cref="StaticCache"/> rendered in.
		/// </summary>
		public ulong StaticRenderedFrame;

		/// <summary>
		/// When <see cref="StaticCache"/> was drawn.
		/// </summary>
		public float StaticDrawnAt;

		/// <summary>
		/// Whether the light was baked when <see cref="StaticCache"/> was drawn: a cache drawn before it was baked holds the
		/// static casters its lightmap holds too, and would shadow them twice.
		/// </summary>
		public bool StaticCacheBaked;

		/// <summary>
		/// The <see cref="SettledCasters"/> stamps <see cref="StaticCache"/> was drawn at: casters that moved after them are drawn
		/// on top each update.
		/// </summary>
		public ulong SettledStamp, RestlessStamp;

		/// <summary>
		/// The casters its last update drew on top of <see cref="StaticCache"/> that have settled since: drawn again, the cache
		/// would hold them.
		/// </summary>
		internal readonly CasterCount NewlySettled = new();

		/// <summary>
		/// The mapper whose view last drew the map.
		/// </summary>
		internal ShadowMapper DrawnBy;

		/// <summary>Whether the light was static when last asked for (<see cref="ShadowLight.Static"/>).</summary>
		internal bool StaticLight;

		/// <summary>
		/// Whether the light keeps a cache now (<see cref="CachesStatic"/>): an update without one draws it too, which the update
		/// budget counts (<see cref="ShadowCache.Update"/>).
		/// </summary>
		internal bool WantsCache => StaticLight || SettledCasters.Settled( MovedStamp );

		/// <summary>Whether its map was ever drawn: a new light's first draw waits for room in the budget, unless it fills the screen.</summary>
		internal bool EverDrawn;

		/// <summary>Its rank for an update this frame (<see cref="ShadowCache.Update"/>): higher goes first.</summary>
		internal float Priority;

		/// <summary>The faces an update draws: 6 for a point light's cube, else 1, twice over while its cache is due.</summary>
		internal int UpdateFaces => (IsCube ? 6 : 1) * (WantsCache && StaticCache is null ? 2 : 1);

		/// <summary>The texels <see cref="UpdateFaces"/> cover.</summary>
		internal long UpdateTexels => (long)UpdateFaces * CurrentResolution * CurrentResolution;

		/// <summary>What a scheduled update holds back of the frame's budget until it draws (<see cref="ShadowCache.Reserved"/>).</summary>
		internal (int Faces, long Texels) Reserved;

		/// <summary>What this frame's draw of it counted against the budget, given back if its frame is abandoned.</summary>
		internal (int Faces, long Texels) Charged;

		/// <summary>
		/// The world's <see cref="StaticCasterChanges.Revision"/> <see cref="StaticCache"/> is up to date with.
		/// </summary>
		public long StaticRevision;

		/// <summary>
		/// The world's <see cref="RenderWorld.SettledChanges"/> revision <see cref="StaticCache"/> is up to date with.
		/// </summary>
		public long SettledRevision;

		/// <summary>
		/// The tags of the views this map is for: it holds the casters they show.
		/// </summary>
		internal uint[] RenderTags, ExcludeTags;

		/// <summary>
		/// The sub-worlds of the views this map is for, whose casters it holds too.
		/// </summary>
		internal ulong SubWorlds;

		/// <summary>
		/// The world whose casters this map holds, by its static caster changes (<see cref="RenderWorld.StaticChanges"/>, one per
		/// world): a light shared by two worlds keeps a map for each.
		/// </summary>
		internal StaticCasterChanges WorldChanges;

		/// <summary>Whether this map is for cube captures (<see cref="ForCapture"/>).</summary>
		internal bool Capture;

		/// <summary>
		/// The same light's map for views with other tags.
		/// </summary>
		internal LightEntry NextFilter;
		public bool Scheduled;
		internal GPUProjectedShadow Projected;
		internal GPUProjectedCubeShadow Cube;
	}

	/// <summary>
	/// Shadow maps by light, of the current host's device's cache, for tests.
	/// </summary>
	internal static ConditionalWeakTable<object, LightEntry> Lights => ShadowCache.OfCurrent?.Lights;

	/// <summary>
	/// Get or create the cache entry for a light seen through <see cref="View"/>'s tags, handling resolution changes and
	/// dropping the static cache if the light moved or a static caster it reaches changed.
	/// </summary>
	LightEntry GetOrCreateCacheEntry( in ShadowLight light, bool isCube, float flScreenSize )
	{
		// A map holds the casters its view shows: its world's (a light can be in more than one), through its tags and
		// sub-worlds, and without those cube captures leave out. Views that differ in any of these keep maps of their own
		var renderTags = View.RenderTags ?? [];
		uint[] excludeTags = View.IgnoreLocalExcludeTags ? [] : View.ExcludeTags ?? [];
		cache.Lights.TryGetValue( light.Key, out var first );
		var entry = first;
		while ( entry is not null && !(entry.WorldChanges == light.StaticChanges && entry.Capture == ForCapture
			&& SameTags( entry.RenderTags, renderTags ) && SameTags( entry.ExcludeTags, excludeTags ) && entry.SubWorlds == View.SubWorlds) )
			entry = entry.NextFilter;

		// ComputeScreenSize returns an area fraction; take its square root to get a fraction of the viewport edge.
		float linearSize = MathF.Sqrt( flScreenSize ) * (int)Math.Max( View.ViewportSize.x, View.ViewportSize.y );
		var frame = FrameCount;
		float previousSize = 0;
		if ( entry is not null )
		{
			if ( entry.UsedFrame == frame )
			{
				linearSize = Math.Max( entry.RequestedSize, linearSize );
			}
			else if ( entry.UsedFrame == frame - 1 )
			{
				previousSize = entry.RequestedSize;
				entry.UndersizedFrames = previousSize < entry.CurrentResolution * ResolutionShrinkFraction
					? Math.Min( entry.UndersizedFrames + 1, ResolutionShrinkFrames )
					: 0;
			}
			else
			{
				entry.UndersizedFrames = 0;
			}
		}

		float requestedSize = Math.Max( previousSize, linearSize );
		int desiredResolution = GetDesiredResolution( requestedSize );

		if ( entry is null )
		{
			entry = new()
			{
				Light = new WeakReference<object>( light.Key ),
				ShadowMap = cache.Acquire( desiredResolution, isCube, LocalShadowDepthFormat ),
				CurrentResolution = desiredResolution,
				IsCube = isCube,
				DebugName = $"{light.Key}_Shadow",
				RenderTags = renderTags.Length == 0 ? [] : (uint[])renderTags.Clone(),
				ExcludeTags = excludeTags.Length == 0 ? [] : (uint[])excludeTags.Clone(),
				SubWorlds = View.SubWorlds,
				WorldChanges = light.StaticChanges,
				Capture = ForCapture,
				CachedTransformVersion = light.TransformVersion,
				MovedStamp = light.MovedStamp,
			};

			if ( first is null )
			{
				cache.Lights.AddOrUpdate( light.Key, entry );
			}
			else
			{
				entry.NextFilter = first.NextFilter;
				first.NextFilter = entry;
			}

			cache.Entries.Add( entry );
		}
		else if ( entry.Type != light.Type || entry.Radius != light.Radius || (light.Type == ShadowLightType.Spot && entry.ConeOuter != light.ConeOuter) )
		{
			// A new kind, radius or cone is a new projection, which neither the map nor its static cache hold yet
			entry.MovedStamp = SettledCasters.Now;
			DropCache( entry );

			if ( entry.IsCube != isCube )
			{
				cache.Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
				entry.ShadowMap = cache.Acquire( entry.CurrentResolution, isCube, LocalShadowDepthFormat );
				entry.IsCube = isCube;
			}
		}

		if ( !entry.Users.Contains( Owner ) ) entry.Users.Add( Owner );
		entry.Type = light.Type;
		entry.Position = light.Position;
		entry.Radius = light.Radius;
		entry.Bias = light.Bias;
		entry.ConeOuter = light.ConeOuter;

		entry.ScreenSize = flScreenSize;
		entry.RequestedSize = linearSize;

		if ( desiredResolution < entry.CurrentResolution )
		{
			bool hold = entry.CurrentResolution <= Limits.MaxResolution
				&& (entry.UndersizedFrames < ResolutionShrinkFrames || requestedSize >= entry.CurrentResolution * ResolutionShrinkFraction);
			if ( hold || entry.RenderedFrame == frame ) desiredResolution = entry.CurrentResolution;
		}

		// A map above the resolution cap skips the resize budget check. Shrinking still waits if the map was drawn this frame.
		if ( entry.CurrentResolution != desiredResolution && entry.EverDrawn && entry.RenderedFrame != 0 && entry.CurrentResolution <= Limits.MaxResolution )
		{
			// Scheduled entries already have a budget reservation.
			entry.StaticLight = light.Static;
			var faces = (entry.IsCube ? 6 : 1) * (entry.WantsCache ? 2 : 1);
			var grows = (long)(desiredResolution * desiredResolution - entry.CurrentResolution * entry.CurrentResolution) * (entry.IsCube ? 6 : 1) * 2;
			if ( (!entry.Scheduled && !cache.HasRoomFor( faces, (long)faces * desiredResolution * desiredResolution )) || (grows > 0 && cache.OverBytes( grows )) )
				desiredResolution = entry.CurrentResolution;
		}

		if ( entry.CurrentResolution != desiredResolution && !DrawnInFlight( entry ) )
		{
			cache.Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.ShadowMap = cache.Acquire( desiredResolution, isCube, LocalShadowDepthFormat );
			entry.StaticCache = null;
			entry.CurrentResolution = desiredResolution;
			entry.UndersizedFrames = 0;
			entry.RenderedFrame = 0;
		}

		if ( entry.CachedTransformVersion != light.TransformVersion )
		{
			entry.CachedTransformVersion = light.TransformVersion;
			entry.MovedStamp = SettledCasters.Now;
			DropCache( entry );
		}

		// Moving a cached caster invalidates maps that cover either its old or its new bounds.
		if ( entry.StaticCache is not null && light.StaticChanges is { } changes && entry.StaticRevision != changes.Revision )
		{
			if ( changes.Touches( entry.StaticRevision, light.Position, light.Radius ) ) DropCache( entry );
			entry.StaticRevision = changes.Revision;
		}

		if ( entry.StaticCache is not null && light.SettledChanges is { } settled && entry.SettledRevision != settled.Revision )
		{
			if ( settled.Touches( entry.SettledRevision, light.Position, light.Radius ) ) DropCache( entry );
			entry.SettledRevision = settled.Revision;
		}

		return entry;
	}

	void DropCache( LightEntry entry )
	{
		cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
		entry.StaticCache = null;
		entry.RenderedFrame = 0;
	}

	/// <summary>
	/// Lights can cache static casters once they settle, even in scenes without explicit static lights.
	/// </summary>
	static bool CachesStatic( in ShadowLight light, LightEntry entry ) => light.Static || SettledCasters.Settled( entry.MovedStamp );

	/// <summary>
	/// An in-flight cache needs a separate draw for the view that submits first. Batch newly settled casters into cache updates.
	/// </summary>
	bool DrawsCache( in ShadowLight light, LightEntry entry, bool inFlight ) => CachesStatic( light, entry )
		&& (entry.StaticCache is null || entry.StaticCacheBaked != light.Baked || (inFlight && entry.StaticRenderedFrame == FrameCount)
			|| (entry.NewlySettled.Value > 0 && RealTime.Now - entry.StaticDrawnAt >= SettledCasters.Seconds));

	/// <summary>
	/// Make <paramref name="view"/> draw the light's cache, made if it has none: its static casters, but a baked light's,
	/// whose lightmaps hold them, and the casters settled now.
	/// </summary>
	void ToCache( in ShadowLight light, LightEntry entry, ref ShadowViewDesc view )
	{
		entry.StaticCache ??= cache.Acquire( entry.CurrentResolution, entry.IsCube, LocalShadowDepthFormat );
		view.Name = entry.DebugName + "_StaticCache";
		view.Target = entry.StaticCache;
		view.StaticFilter = light.Baked ? StaticFilter.SettledNoStatic : StaticFilter.Settled;
		view.SettledStamp = entry.SettledStamp = SettledCasters.Stamp;
		view.RestlessStamp = entry.RestlessStamp = SettledCasters.RestlessStamp;
		entry.StaticRenderedFrame = FrameCount;
		entry.StaticDrawnAt = RealTime.Now;
		entry.StaticCacheBaked = light.Baked;
		entry.StaticRevision = light.StaticChanges?.Revision ?? 0;
		entry.SettledRevision = light.SettledChanges?.Revision ?? 0;
	}

	/// <summary>
	/// Make <paramref name="view"/> draw the light's map: a copy of its cache with the casters it doesn't hold on top, counting
	/// those that have settled since; without one, every caster, but a baked light's static ones.
	/// </summary>
	static void ToMap( in ShadowLight light, LightEntry entry, ref ShadowViewDesc view )
	{
		view.Target = entry.ShadowMap;
		view.CachedStatic = entry.StaticCache;
		if ( entry.StaticCache is null )
		{
			view.StaticFilter = light.Baked ? StaticFilter.NoStatic : StaticFilter.Any;
			return;
		}

		view.StaticFilter = StaticFilter.Unsettled;
		view.SettledStamp = entry.SettledStamp;
		view.RestlessStamp = entry.RestlessStamp;
		entry.NewlySettled.Value = 0;
		view.NewlySettled = entry.NewlySettled;
	}

	/// <summary>
	/// Whether two tag sets hold the same tags, in any order.
	/// </summary>
	static bool SameTags( uint[] a, uint[] b )
	{
		a ??= [];
		b ??= [];
		if ( a == b ) return true;
		if ( a.Length != b.Length ) return false;

		foreach ( var tag in a )
		{
			if ( Array.IndexOf( b, tag ) < 0 ) return false;
		}

		return true;
	}

	/// <summary>
	/// <see cref="ShadowCache.Update"/> for the current host's device, in its frame.
	/// </summary>
	public static void Update() => ShadowCache.OfCurrent?.UpdateFor( RenderHost.Current );

	/// <summary>
	/// <see cref="ShadowCache.Reset"/> for the current host's device: for tests, so one test's lights going stale can't be
	/// evicted in the middle of another's.
	/// </summary>
	internal static void ResetCache() => ShadowCache.OfCurrent?.Reset();

	/// <summary>
	/// Called when a light is removed from the scene. Returns its shadow maps to the pool of the current host's device.
	/// </summary>
	public static void OnLightRemoved( object light ) => ShadowCache.OfCurrent?.OnLightRemoved( light );

	static Matrix ClipToTexture => new(
		0.5f, 0.0f, 0.0f, 0.5f,
		0.0f, -0.5f, 0.0f, 0.5f,
		0.0f, 0.0f, 1.0f, 0.0f,
		0.0f, 0.0f, 0.0f, 1.0f
	);

	/// <summary>
	/// Rasterizer bias scales with the texel-to-depth ratio, normalized to a 45° half-angle at the reference resolution.
	/// </summary>
	static float ComputeBiasScale( float halfAngleDegrees, int resolution )
	{
		const int BiasScaleReferenceResolution = 1024;

		// Increasing bias for low resolutions or wide cones detaches shadows from their casters.
		return Math.Min( 1f, MathF.Tan( halfAngleDegrees * MathF.PI / 180f )
			* BiasScaleReferenceResolution
			/ Math.Max( resolution, 1 ) );
	}

	/// <summary>
	/// <paramref name="depthBias"/>, a whole number of depth steps, scaled by <paramref name="scale"/> (<see cref="ComputeBiasScale"/>)
	/// without truncating it away: a bias that isn't zero keeps at least one step its way. Truncated, the default -1 came to 0
	/// for every spot light narrower than 45 degrees at full resolution, which then drew its 16-bit map with no constant bias
	/// and acned whatever it lit.
	/// </summary>
	internal static int ScaleDepthBias( int depthBias, float scale )
	{
		var scaled = (int)(depthBias * scale);
		return scaled == 0 && depthBias != 0 && scale > 0 ? Math.Sign( depthBias ) : scaled;
	}

	/// <summary>
	/// <paramref name="worldToShadow"/>, as a shadow lookup reads it (row vectors: <c>mul( float4( p, 1 ), m )</c>), with
	/// <paramref name="bias"/> added to the depth it compares: z/w + bias, as the sun's lookups add theirs
	/// (<c>Light.ShadowBias</c>). In the matrix, so the shaders' records and every compiled shader reading them stay as they are.
	/// </summary>
	internal static Matrix WithCompareBias( Matrix worldToShadow, float bias )
	{
		if ( bias == 0 ) return worldToShadow;
		ref var m = ref worldToShadow._numerics;
		m.M31 += bias * m.M41;
		m.M32 += bias * m.M42;
		m.M33 += bias * m.M43;
		m.M34 += bias * m.M44;
		return worldToShadow;
	}

	// A view that submits first must redraw an in-flight map. Other valid maps follow the update schedule.
	bool ReusesLocalMap( LightEntry entry, out bool inFlight )
	{
		inFlight = DrawnInFlight( entry );
		if ( inFlight ) return false;
		if ( entry.RenderedFrame == FrameCount ) return true;
		if ( entry.RenderedFrame == 0 ) return false;
		return !entry.Scheduled;
	}

	ShadowViewDesc LocalView( in ShadowLight light, LightEntry entry, float halfAngle )
	{
		var bias = ComputeBiasScale( halfAngle, entry.CurrentResolution );
		return new ShadowViewDesc
		{
			Name = entry.DebugName,
			Position = light.Position,
			Rotation = light.Rotation,
			FieldOfView = 2.0f * halfAngle,
			ZNear = 1.0f,
			ZFar = light.Radius,
			Resolution = entry.CurrentResolution,
			DepthBias = ScaleDepthBias( Limits.DepthBias, bias ),
			SlopeScaledDepthBias = Limits.SlopeScale * bias,
		};
	}

	/// <summary>
	/// A light waits for its first shadow draw if the update exceeds the remaining budget, unless it fills the screen or already has a reservation.
	/// </summary>
	bool Waits( in ShadowLight light, LightEntry entry )
	{
		entry.StaticLight = light.Static;
		if ( entry.EverDrawn || entry.Scheduled || entry.ScreenSize >= 1f || cache.HasRoomFor( entry.UpdateFaces, entry.UpdateTexels ) ) return false;

		// Keep the waiting entry live so the next frame can schedule its first draw.
		entry.LastFrame = RealTime.Now;
		entry.UsedFrame = FrameCount;
		Denied = ShadowDenial.Waiting;
		return true;
	}

	/// <summary>
	/// Refund faces that reused their static cache copy without drawing additional casters.
	/// </summary>
	internal void Refund( ShadowMap map, int faces )
	{
		foreach ( var entry in Drawn )
		{
			if ( entry.ShadowMap != map ) continue;
			var texels = (long)faces * entry.CurrentResolution * entry.CurrentResolution;
			cache.Spend( -faces, -texels );
			entry.Charged = (entry.Charged.Faces - faces, entry.Charged.Texels - texels);
			return;
		}
	}

	void MarkLocalMapDrawn( LightEntry entry, int faces )
	{
		var texels = (long)faces * entry.CurrentResolution * entry.CurrentResolution;
		cache.Unreserve( entry );
		cache.Spend( faces, texels );
		entry.Charged = (faces, texels);
		entry.EverDrawn = true;
		entry.RenderedFrame = FrameCount;
		entry.DrawnBy = this;
		Drawn.Add( entry );
	}

	/// <summary>
	/// Why the last light asked for (<see cref="FindOrCreateShadowMaps"/>, <see cref="FindOrCreateExtraSunShadow"/>) got no
	/// map, and the resolution of the one it got, or 0: for the editor's inspector (<see cref="ShadowReport"/>).
	/// </summary>
	internal ShadowDenial Denied;
	internal int Granted;

	void UseLocalMap( LightEntry entry )
	{
		Granted = entry.CurrentResolution;
		ShadowsAllocated++;
		entry.LastFrame = RealTime.Now;
		entry.UsedFrame = FrameCount;
	}

	int GetDesiredResolution( float linearSize )
	{
		// Round down to nearest power of two
		int desiredSize = 1 << BitOperations.Log2( (uint)Math.Max( linearSize, 1 ) );

		return Math.Clamp( desiredSize, 128, Limits.MaxResolution );
	}

	/// <summary>
	/// Find a cached shadow map or create a new one for a local light and the current <see cref="View"/>.
	/// Returns an index to the shadow maps structured buffer
	/// </summary>
	internal uint FindOrCreateShadowMaps( in ShadowLight light, float flScreenSize )
	{
		(Denied, Granted) = (ShadowDenial.None, 0);
		if ( !LocalShadowsEnabled )
		{
			Denied = ShadowDenial.QualityOff;
			return InvalidShadowIndex;
		}

		if ( ShadowsAllocated >= Limits.MaxShadows )
		{
			Denied = ShadowDenial.Budget;
			return InvalidShadowIndex;
		}

		// Reflections without shadows don't wait on this frame's shadow maps
		if ( View.NoShadows )
			return InvalidShadowIndex;

		return light.Type switch
		{
			ShadowLightType.Spot => FindOrCreateProjectedShadowMap( light, flScreenSize ),
			ShadowLightType.Point => FindOrCreateProjectedCubeShadowMap( light, flScreenSize ),
			_ => InvalidShadowIndex
		};
	}

	internal void DoDirectionalLight( in ShadowLight light )
	{
		if ( Limits.CascadesEnabled )
			FindOrCreateDirectionalShadowMaps( light );

		// Lighting must stay current even without shadows or when cached cascades are reused.
		GPUDirectionalLightData.Enabled = true;
		GPUDirectionalLightData.Color = new Vector4( light.Color, light.FogStrength );
		GPUDirectionalLightData.Direction = new Vector4( light.Direction, 0 );
	}
}
