namespace Borealis.Shadows;

/// <summary>
/// How shadows are budgeted and filtered (<see cref="RenderHost.Shadows"/>). The defaults are s&amp;box's.
/// </summary>
public class ShadowSettings
{
	/// <summary>Most local lights that cast shadows; the smallest on screen lose theirs first.</summary>
	public virtual int MaxShadows { get; set; } = 256;

	/// <summary>Largest local light shadow map, which is sized by the light's size on screen.</summary>
	public virtual int MaxResolution { get; set; } = 1024;

	/// <summary>Shadow filtering: 0 off, 1 low, 2 medium, 3 high, 4 penumbra.</summary>
	public virtual int Filter { get; set; } = 3;

	/// <summary>Most cascades the sun's shadows fit the view with.</summary>
	public virtual int MaxCascades { get; set; } = 3;

	/// <summary>Each cascade's resolution, rounded down to a multiple of 32, with a minimum of 32.</summary>
	public virtual int MaxCascadeResolution
	{
		get;
		set => field = SnapCascadeResolution( value );
	} = 2048;

	internal static int SnapCascadeResolution( int resolution ) => Math.Max( resolution / 32, 1 ) * 32;

	/// <summary>How far from the camera the sun casts shadows.</summary>
	public virtual float CascadeDistance { get; set; } = 15000;

	/// <summary>Outer radius of the sun's static clipmaps. At or below CascadeDistance disables them.</summary>
	public virtual float DistantShadowDistance { get; set; }

	/// <summary>Resolution of each distant clipmap, independent of the dynamic cascades.</summary>
	public virtual int DistantShadowResolution { get; set; } = 1024;

	/// <summary>Whether the sun casts shadows.</summary>
	public virtual bool CascadesEnabled { get; set; } = true;

	/// <summary>Whether spot and point lights cast shadows.</summary>
	public virtual bool LocalEnabled { get; set; } = true;

	/// <summary>
	/// Local light shadow work a frame, in point lights' worth of faces (6 each) at <see cref="MaxResolution"/> (<see cref="ShadowCache.Budget"/>).
	/// Moved and resized lights and lights filling the screen always update, and new lights come in as there's room.
	/// </summary>
	public virtual int MaxUpdatesPerFrame { get; set; } = 8;

	/// <summary>
	/// The most megabytes of shadow map textures held before pooled maps are freed and local maps stop growing (they keep the
	/// size they have); 0 for no cap.
	/// </summary>
	public virtual int MaxResidentMegabytes { get; set; } = 512;

	/// <summary>Rasterizer depth bias for shadow views; more negative is stronger.</summary>
	public virtual int DepthBias { get; set; } = -1;

	/// <summary>Rasterizer slope scaled depth bias for shadow views; more negative is stronger.</summary>
	public virtual float SlopeScale { get; set; } = -1.5f;

	/// <summary>Screen size, in percent, below which a spot light casts no shadow.</summary>
	public virtual float SizeCullThreshold { get; set; } = 0.25f;

	/// <summary>
	/// Whether casters whose vertices move in their shaders (swaying foliage) cast shadows. No cache can hold them, so every
	/// shadow view draws them every frame; off leaves them out of every shadow.
	/// </summary>
	public virtual bool AnimatedCasters { get; set; } = true;
}
