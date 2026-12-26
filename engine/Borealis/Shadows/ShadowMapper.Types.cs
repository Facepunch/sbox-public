namespace Borealis.Shadows;

/// <summary>
/// The kind of light a shadow is for - the values of native's <c>LightType_t</c>.
/// </summary>
internal enum ShadowLightType
{
	Point = 1,
	Directional = 2,
	Spot = 3,
}

/// <summary>
/// A light as <see cref="ShadowMapper"/> sees it.
/// </summary>
internal struct ShadowLight
{
	/// <summary>
	/// Identifies the light in the shadow map cache. Held weakly.
	/// </summary>
	public object Key;

	public ShadowLightType Type;
	public Vector3 Position;
	public Rotation Rotation;

	/// <summary>
	/// Changes whenever the light moves, which invalidates its cached shadow.
	/// </summary>
	public int TransformVersion;

	/// <summary>
	/// When the light last moved in its world (<see cref="RenderWorld.MovedStamps"/>), seen or not.
	/// </summary>
	public ulong MovedStamp;

	public float Radius;

	/// <summary>
	/// A spot light's outer cone angle from its axis, in degrees.
	/// </summary>
	public float ConeOuter;

	public float Hardness;
	public float Bias;

	/// <summary>
	/// Baked lights leave static casters to the lightmaps.
	/// </summary>
	public bool Baked;

	/// <summary>
	/// Where the light's world has changed static casters, which its cache must redraw for.
	/// </summary>
	public StaticCasterChanges StaticChanges;

	/// <summary>
	/// Where the light's world has changed settled casters, which its cache, or a sun's cached far cascade, must redraw for.
	/// </summary>
	public StaticCasterChanges SettledChanges;

	/// <summary>The sun's world, to find casters that entered the distant levels after the last fill.</summary>
	public RenderWorld World;

	/// <summary>
	/// A light that doesn't move keeps its static and settled casters in a cache, and only re-renders the others.
	/// </summary>
	public bool Static;

	/// <summary>
	/// Directional: whether it casts at all.
	/// </summary>
	public bool ShadowsEnabled;

	/// <summary>
	/// Directional: the way the light travels.
	/// </summary>
	public Vector3 Direction;

	/// <summary>
	/// Directional: color and fog strength, for <see cref="GPUDirectionalLight"/>.
	/// </summary>
	public Vector3 Color;
	public float FogStrength;

	public int Cascades;
	public float CascadeSplitRatio;
}

/// <summary>
/// The view shadows are being made for: sun cascades are fit to it, and local shadow maps sized by it.
/// </summary>
internal struct ShadowViewInfo
{
	/// <summary>
	/// Inverse of the view's reverse-Z projection: clip space to camera-relative view space, row-vector convention.
	/// Sun cascades are fit in view space so they don't pick up float error from where the camera is in the world.
	/// </summary>
	public System.Numerics.Matrix4x4 ProjectionToView;

	/// <summary>
	/// Turns view space directions into world space directions, row-vector convention. Rotation only.
	/// </summary>
	public System.Numerics.Matrix4x4 ViewToWorldRotation;

	public Vector3 CameraPosition;

	/// <summary>
	/// The camera's own view, which keeps its sun's cached far cascade (<see cref="ShadowMapper.FarCascadeCache"/>); null
	/// for none.
	/// </summary>
	public object Camera;

	/// <summary>
	/// The main viewport's size in pixels.
	/// </summary>
	public Vector2 ViewportSize;

	/// <summary>
	/// A 3D skybox view: fully static and baked, so the sun lights it but casts no cascades.
	/// </summary>
	public bool IsSkybox;

	/// <summary>
	/// The view's tags, which shadow views filter casters by, as native's inherit their parent view's. Null for none.
	/// </summary>
	public uint[] RenderTags, ExcludeTags;

	/// <summary>
	/// This view's exclusions remove no casters, so its local maps have the same casters as an unexcluded view.
	/// </summary>
	public bool IgnoreLocalExcludeTags;

	/// <summary>
	/// A planar refraction's view (<see cref="RenderView.ClipPlane"/>): it takes the cascades another view drew this frame
	/// whatever tags it leaves out and with fewer sub-worlds (the debug ones), as native's views do; what it leaves out is the
	/// surface it looks through.
	/// </summary>
	public bool SharesCascades;

	/// <summary>
	/// The sub-worlds the view draws (<see cref="RenderView.SubWorlds"/>), whose casters its shadow views draw too.
	/// </summary>
	public ulong SubWorlds;

	/// <summary>
	/// A reflection view: no contact shadows, and cascades fit to its own mirrored camera are reused by no other view.
	/// </summary>
	public bool IsReflection;

	/// <summary>
	/// A reflection that draws no shadow maps of its own (<c>r.reflections.shadows</c> off): only the sun shadows it, with the
	/// cascades it draws for the view it reflects for (<see cref="ShadowMapper.Lead"/>), and without a lead nothing does.
	/// </summary>
	public bool NoShadows;

	/// <summary>
	/// The view the sun's shadow views take as their root (LODs, tags, the camera's attributes) when it isn't the one being
	/// drawn: a lead view's (<see cref="ShadowMapper.Lead"/>). Null for the view being drawn.
	/// </summary>
	public object Root;

	/// <summary>
	/// What else in the view decides what its cascades draw, past the fit and tags: another view takes cascades drawn for a
	/// lead only when this matches too.
	/// </summary>
	public (float FieldOfView, float ViewportWidth, float TextureLodScale, float FallbackTextureLodScale, bool Capture, object HostView) RootState;
}

/// <summary>
/// One view to render into a shadow map: a sun cascade, a spot light, or a cube face.
/// </summary>
internal struct ShadowViewDesc
{
	public string Name;

	public Vector3 Position;
	public Rotation Rotation;

	public bool Orthographic;

	/// <summary>
	/// Perspective: the square view's field of view, in degrees.
	/// </summary>
	public float FieldOfView;

	/// <summary>
	/// Orthographic: the view's size in world units.
	/// </summary>
	public float Width, Height;

	public float ZNear, ZFar;

	/// <summary>
	/// The square viewport, in pixels.
	/// </summary>
	public int Resolution;

	public ShadowMap Target;

	/// <summary>
	/// The view it takes its root from when it isn't the main view's (<see cref="ShadowViewInfo.Root"/>); null for that.
	/// </summary>
	public object Root;

	/// <summary>
	/// The cube face to render, for a cube target.
	/// </summary>
	public int Slice;

	/// <summary>
	/// Which casters it draws: a cache's static and settled ones, what moves on top of one, or none of the static ones when
	/// they come from lightmaps.
	/// </summary>
	public StaticFilter StaticFilter;

	/// <summary>
	/// Rasterizer depth bias - native's <c>RsDepthBiasStateOverride_t</c>.
	/// </summary>
	public int DepthBias;
	public float SlopeScaledDepthBias;

	/// <summary>
	/// A cache of the static and settled casters already rendered for this map: it's copied in instead of clearing, and only
	/// the casters that move are rendered on top.
	/// </summary>
	public ShadowMap CachedStatic;

	/// <summary>
	/// Orthographic: size cull casters by this view's texel size rather than the main view's screen.
	/// </summary>
	public bool TexelSized;

	/// <summary>
	/// Orthographic: pick mesh LODs by this view's texel size rather than the main view's screen.
	/// </summary>
	public bool TexelLods;

	/// <summary>
	/// With <see cref="TexelLods"/> in the far cascade's cache and the view over it: a static caster that animates only some of
	/// its LODs is cached at the others (<see cref="ViewPass.SplitsLods"/>).
	/// </summary>
	public bool SplitsLods;

	/// <summary>
	/// The <see cref="SettledCasters"/> stamp a <see cref="StaticFilter.Settled"/> or <see cref="StaticFilter.Unsettled"/> view
	/// splits casters at.
	/// </summary>
	public ulong SettledStamp;

	/// <summary>
	/// <see cref="SettledStamp"/> for restless casters.
	/// </summary>
	public ulong RestlessStamp;

	/// <summary>
	/// Where an <see cref="StaticFilter.Unsettled"/> view counts the casters it draws that have settled since.
	/// </summary>
	public CasterCount NewlySettled;

	/// <summary>
	/// The part of the target drawn, in texels; empty for all of it. A view of part of a map is sized to it.
	/// </summary>
	public Rect Viewport;

	/// <summary>
	/// Several views of parts of one map in a frame each have their own number.
	/// </summary>
	public int Region;

	/// <summary>
	/// <see cref="CachedStatic"/> is held wrapped around: the target's texel (x, y) is its texel ((x + offset.x) mod size, ...).
	/// </summary>
	public Vector2Int CacheOffset;

	/// <summary>
	/// A sun cascade's view that leaves out casters whose shadows can't reach the pixels reading it (<see cref="HasReceivers"/>).
	/// </summary>
	public ShadowReceivers Receivers;
	public bool HasReceivers;
}

/// <summary>
/// A count a shadow view's culling writes for the mapper to read the next frame.
/// </summary>
internal sealed class CasterCount
{
	public int Value;
}

/// <summary>
/// Renders the shadow views <see cref="ShadowMapper"/> asks for.
/// </summary>
internal interface IShadowRenderer
{
	/// <summary>
	/// Render, or queue for rendering, a shadow view. Returns its world to projection matrix - reverse-Z,
	/// row-vector convention, absolute world space - which is what shaders look the shadow map up with.
	/// </summary>
	System.Numerics.Matrix4x4 RenderShadowView( in ShadowViewDesc view );

	/// <summary>
	/// The depth target a sun cascade renders into this frame.
	/// </summary>
	ShadowMap GetCascadeTarget( int cascade, int resolution );

	/// <summary>
	/// The depth target an extra sun's shadow renders into this frame.
	/// </summary>
	ShadowMap GetExtraSunTarget( int sun, int resolution );
}

/// <summary>
/// A shadow map's depth texture, created the first time it's needed - so working out shadows is pure CPU
/// work, and a renderer can create the textures later, when it records.
/// </summary>
internal sealed class ShadowMap : IDisposable
{
	GpuTexture texture;

	public int Resolution { get; }
	public bool IsCube { get; }
	public TextureFormat Format { get; }

	readonly GpuDevice device;

	public ShadowMap( GpuDevice device, int resolution, bool isCube, TextureFormat format )
	{
		this.device = device;
		Resolution = resolution;
		IsCube = isCube;
		Format = format;
	}

	public bool HasTexture => texture is not null;

	/// <summary>Its texture's bytes once it exists, before the driver's own overhead; 0 before.</summary>
	public long Bytes => texture is null ? 0 : (long)Resolution * Resolution * (IsCube ? 6 : 1) * (Format == TextureFormat.D16 ? 2 : 4);
	public bool IsDisposed { get; private set; }

	/// <summary>
	/// Moves on each time a shadow view draws into it, so a copy of it can tell whether it changed.
	/// </summary>
	public ulong Version { get; set; }

	/// <summary>
	/// The frame a sun's cascade or extra sun last asked for it as its target: the host's (<see cref="RenderHost.FrameCount"/>)
	/// for a shared set's, the system's own for its own.
	/// </summary>
	public ulong UsedFrame { get; set; }

	public GpuTexture Texture
	{
		get
		{
			if ( texture is not null ) return texture;
			texture = device.CreateTexture( TextureDesc.Target( Resolution, Resolution, Format ) with { Cube = IsCube }, IsCube ? "Shadow Cube" : $"ShadowPool_{Resolution}" );
			System.Threading.Interlocked.Add( ref device.ShadowMapBytes, Bytes );
			return texture;
		}
	}

	public void Dispose()
	{
		if ( texture is not null ) System.Threading.Interlocked.Add( ref device.ShadowMapBytes, -Bytes );
		texture?.Dispose();
		texture = null;
		IsDisposed = true;
	}
}
