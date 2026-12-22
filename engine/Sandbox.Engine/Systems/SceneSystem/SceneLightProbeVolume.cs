namespace Sandbox;

/// <summary>
/// Keep this internal for now
/// </summary>
internal class SceneLightProbe : SceneObject
{
	/// <summary>A probe volume lights its world's objects inside it; it isn't drawn.</summary>
	internal override bool LightsWorld => true;

	internal SceneLightProbe( SceneWorld sceneWorld,
		Texture texture,
		Texture indicesTexture,
		Texture scalarsTexture,
		BBox bounds,
		Transform transform,
		int handshake,
		int renderPriority,
		float atlasZScale = 1.0f,
		float atlasZOffset = 0.0f,
		uint[] lightGroups = null, BBox atlasRegion = default ) : base()
	{
		Assert.IsValid( sceneWorld );

		// As native's CLightProbeVolumeObjectDesc::Create made it: its flags, and no bounds until they're set
		MakeManaged( sceneWorld, null, Rendering.SceneObjectFlags.IsLightVolume | Rendering.SceneObjectFlags.IsLight | Rendering.SceneObjectFlags.IsIndirectLight );
		KeepFixedBounds( false );

		ProbeTexture = texture;
		IndicesTexture = indicesTexture;
		ScalarsTexture = scalarsTexture;
		BoxMins = bounds.Mins;
		BoxMaxs = bounds.Maxs;
		Handshake = handshake;
		RenderPriority = renderPriority;
		AtlasZScale = Math.Max( atlasZScale, float.Epsilon );
		AtlasZOffset = atlasZOffset;
		AtlasRegion = atlasRegion;
		LightGroups = lightGroups ?? [0];

		LocalBounds = bounds;
		Transform = transform;

		RenderingEnabled = true;

		// Its box where it's placed (later moves leave them, as native's PlaceInWorld bounds Hammer's)
		KeepBounds( TransformBounds( Transform, bounds ) );
	}

	/// <summary>The volume's probe texture and its direct light indices and scalars, as it was made with them.</summary>
	internal Texture ProbeTexture { get; }
	internal Texture IndicesTexture { get; }
	internal Texture ScalarsTexture { get; }

	/// <summary>The handshake objects the map compiler bound to this volume carry (<c>m_nHandshake</c>).</summary>
	internal int Handshake { get; }

	/// <summary>The box it lights, in its own space.</summary>
	internal Vector3 BoxMins { get; }
	internal Vector3 BoxMaxs { get; }

	/// <summary>The fraction of its textures' depth that is this volume's, when volumes share an atlas (1: all of it).</summary>
	internal float AtlasZScale { get; }

	/// <summary>Where this volume's part of its textures' depth starts, when volumes share an atlas (0: at the start).</summary>
	internal float AtlasZOffset { get; }
	internal BBox AtlasRegion { get; }

	/// <summary>Of two volumes holding an object, the higher priority lights it.</summary>
	internal int RenderPriority { get; }

	/// <summary>
	/// The light groups it lights, by token: the ones it was made with (a native tool's), else the default group ("",
	/// token 0), as native's volume object always has, so objects in no group of their own are lit by it.
	/// </summary>
	internal uint[] LightGroups { get; }
}
