using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>The resident cull entry layout is generated from <c>sbox/records.slangh</c>.</summary>
internal partial struct ResidentCullEntry
{
	/// <summary>Bit in <see cref="Batch"/> marking entries that the prepass draws into the ID target.</summary>
	public const uint PrepassIds = 0x80000000u;
}

/// <summary><c>borealis_resident_cull_cs</c>'s <c>BorealisResidentCull_t</c> (<see cref="HandFilledConstants"/>).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct ResidentCullConstants
{
	/// <summary>Item and view offsets are in bytes. Each entry needs one thread.</summary>
	public uint Items, ItemCount, Views, Entries;

	/// <summary>Bindless fragment and draw table slots, frame stamp and region slot for wave-uniform reads.</summary>
	public uint Fragments, Draws, Frame, FrameSlot;

	/// <summary>
	/// A nonzero Expand selects expansion of one plan. Expand, ExpandMap and ExpandHeaders are byte offsets in its
	/// records buffer.
	/// </summary>
	public uint Expand, ExpandMap, ExpandHeaders, MeshletRuns;

	/// <summary>
	/// LOD table slot and draw coverage. The fade stamp packs time in 1/256 s ticks into bits 0-13 and frame into bits
	/// 14-23.
	/// </summary>
	public uint LodTable, LodCount, LodFadeNow, LodFadeTicks;

	/// <summary>
	/// A nonzero Squeeze gives the table's byte offset for a post-cull dispatch with one group per multi-draw. Merge
	/// enables instancing of identical commands and RowGroups sets the dispatch row width.
	/// </summary>
	public uint Squeeze, SqueezeRuns, Merge, RowGroups;

	/// <summary>
	/// Bindless slot of the frame's transforms, which an expansion places model-space bounds by
	/// (<see cref="Borealis.Gpu.GpuContext.ResidentMeshes.LocalBounds"/>), or <see cref="uint.MaxValue"/>.
	/// </summary>
	public uint Transforms, Pad0, Pad1, Pad2;
}
