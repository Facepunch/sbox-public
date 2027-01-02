namespace Borealis;

/// <summary>
/// Inputs and outputs used to cull unused layers and synchronize graphics with async compute.
/// Camera stages declare untracked access because their command lists can reference additional resources.
/// </summary>
[Flags]
internal enum FrameResources : ushort
{
	None = 0,

	/// <summary>
	/// The depth with min and max in every mip (<see cref="DepthChainLayer"/>, <c>DepthChainDownsample</c>).
	/// </summary>
	DepthChain = 1 << 0,

	/// <summary>
	/// The quarter-resolution depth bloom objects test against (<see cref="QuarterDepthDownsampleLayer"/>).
	/// </summary>
	QuarterDepth = 1 << 1,

	/// <summary>
	/// Bloom objects drawn into the bloom target the bloom effect reads (<see cref="BloomLayer"/>,
	/// <c>QuarterResEffectsBloomInputTexture</c>).
	/// </summary>
	BloomObjects = 1 << 2,

	/// <summary>
	/// Glass's depth for the frame copy's mask (<see cref="RefractionStencilLayer"/>).
	/// </summary>
	RefractionStencil = 1 << 4,

	/// <summary>The main view's depth attachment.</summary>
	Depth = 1 << 5,


	/// <summary>The ambient occlusion effect's output and history.</summary>
	AmbientOcclusion = 1 << 7,

	/// <summary>The screen-space contact shadow mask.</summary>
	ContactShadows = 1 << 8,

	/// <summary>The reflection effect's output and history.</summary>
	Reflections = 1 << 9,

	/// <summary>Shadow maps, including their cached contents.</summary>
	ShadowMaps = 1 << 10,

	/// <summary>Instance ids and indirect draw arguments written by <see cref="OcclusionCullLayer"/>.</summary>
	CulledInstances = 1 << 11,

	/// <summary>Each pixel's triangle's normal, from the prepass's ids (<see cref="IdsNormalsLayer"/>, <c>BorealisIdsNormals</c>).</summary>
	IdsNormals = 1 << 12,

	/// <summary>The main view's sun shadow views' receiver masks (<see cref="ShadowReceiverMaskLayer"/>).</summary>
	ShadowReceivers = 1 << 13,

	/// <summary>Scene and water depth for Hi-Z, separate from the opaque scene's depth attachment.</summary>
	WaterDepth = 1 << 14,

	/// <summary>Arbitrary shader, camera-hook or custom-object accesses. Outstanding compute must finish first.</summary>
	Untracked = 1 << 15,
}
