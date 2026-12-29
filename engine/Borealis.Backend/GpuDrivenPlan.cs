using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;

namespace Borealis.Backend;

/// <summary>Resident plans are keyed by shader mode, render targets and cull options.</summary>
internal sealed class GpuDrivenPlans
{
	readonly List<GpuDrivenPlan> plans = new();

	/// <summary>
	/// A plan must match the list version and record epoch. Calls that use visibility runs also require a matching
	/// visibility epoch.
	/// </summary>
	public GpuDrivenPlan Find( in GpuDrivenPlan.CallKey key, int version, int batches, GpuDrivenTables tables )
	{
		lock ( plans )
		{
			foreach ( var plan in plans )
			{
				if ( plan.Key == key ) return plan.Version == version && plan.Batches == batches && plan.RecordsCurrent( tables )
					&& (plan.VisibilityEpoch == tables.VisibilityEpoch || !(key.Ids || key.Lists || key.Visibility)) ? plan : null;
			}

			return null;
		}
	}

	public void Keep( GpuDrivenPlan plan )
	{
		lock ( plans )
		{
			RetireLocked( plan.Key );
			plans.Add( plan );
		}
	}

	public void Drop( in GpuDrivenPlan.CallKey key )
	{
		lock ( plans ) RetireLocked( key );
	}

	/// <summary>Retire every plan: their list was dropped.</summary>
	public void RetireAll()
	{
		lock ( plans )
		{
			foreach ( var plan in plans ) plan.Retired = true;
			plans.Clear();
		}
	}

	/// <summary>The caller holds the plans lock while marking and removing stale plans.</summary>
	void RetireLocked( in GpuDrivenPlan.CallKey key )
	{
		for ( int i = plans.Count - 1; i >= 0; i-- )
		{
			if ( plans[i].Key != key ) continue;
			plans[i].Retired = true;
			plans.RemoveAt( i );
		}
	}

	public int Count
	{
		get
		{
			lock ( plans ) return plans.Count;
		}
	}
}

/// <summary>
/// Cached buckets, batch records and multi-draws for a resident list. Workers validate material versions and
/// pass-dependent bucket state before reusing the plan.
/// </summary>
internal sealed class GpuDrivenPlan
{
	public readonly record struct CallKey( uint Mode, Format Color, Format Depth, int Samples, bool NoColor, bool Ids, bool Lists, bool Visibility, bool KeepsOrder, GpuContext.ResidentFilter Filter, bool Meshlets = false, bool MeshTasks = false, OverlayStencil Stencil = OverlayStencil.None, bool Shadow = false );

	public CallKey Key;
	public int Version;
	public int Batches;

	public int VisibilityEpoch;

	public int RecordEpoch, PageEpoch;

	// Both resident culling and recording need valid records. Recheck once per retirement, under the plans lock.
	public bool RecordsCurrent( GpuDrivenTables tables )
	{
		var epoch = tables.RecordEpoch;
		if ( RecordEpoch == epoch ) return true;
		if ( PageEpoch != tables.PageEpoch ) return false;

		foreach ( var (material, _, records) in Materials )
			if ( material.RecordVersion != records ) return false;
		foreach ( var (material, _, records) in SurfaceMaterials )
			if ( material.RecordVersion != records ) return false;

		RecordEpoch = epoch;
		return true;
	}

	/// <summary>Its buckets' commands and fragments, its multi-draws' slots, and the compacted slots it uses.</summary>
	public int Commands, Fragments, Written, CompactUsed;

	/// <summary>First slot reserved for compacted multi-draws.</summary>
	public int CompactBase;

	public List<BackendContext.GpuDrivenBucket> Buckets;

	/// <summary>Per bucket: its first batch's material, object attributes and variant (none for a surface's), and its stages' attribute hashes.</summary>
	public (GpuMaterial Material, ShaderParameters Attributes, ShaderVariant Variant, int VertexAttributes, int PixelAttributes)[] Checks;

	/// <summary>Every material the batches draw with, and its version then.</summary>
	public (BackendMaterial Material, int Version, int RecordVersion)[] Materials;
	public (SurfaceMaterial Material, int Version, int RecordVersion)[] SurfaceMaterials;
	public GpuMaterial[] OtherMaterials;

	/// <summary>Version of each object attribute set used to build lighting records.</summary>
	public (BackendParameters Attributes, int Version)[] Attributes;

	/// <summary>Geometry with a lifetime check or a frame-use side effect; kept plans must still call Use.</summary>
	public BackendModel[] Models;
	public IBackendGeometry[] Geometries;

	/// <summary>
	/// The first successful bucket check collects pass input names.
	/// A later successful check saves the first fingerprint of their values.
	/// </summary>
	public GpuDrivenPlanReads Reads;

	public uint[] BatchRecords;

	/// <summary>Coarse bounds in entry-map order for large resident mesh plans.</summary>
	public BackendContext.ResidentGroup[] Groups;

	/// <summary>Maximum fragments per run eligible for phase two, before the view rejects groups.</summary>
	public int[] HiZCounts;

	/// <summary>
	/// For filtered calls, <see cref="MovedAt"/> indexes each record's moved words. A value of -1 means every view
	/// keeps the record.
	/// </summary>
	public uint[] Moved;
	public int[] MovedAt;
	public (int Bucket, BufferHandle Page, IndexFormat Format, int First, int Count)[] Runs;

	/// <summary>By multi-draw: whether it draws forward's compacted triangles, from the frame's compacted buffer rather than an index page.</summary>
	public bool[] Compacted;
	public bool[] Drawn;

	/// <summary>Its multi-draws' words in a resident cull's view region (first command slot, count), made the first time.</summary>
	public uint[] ResidentRunWords;

	/// <summary>
	/// The first setup uploads the batch records and entry map, then expands the entry records and mesh headers on the
	/// GPU. Retiring the plan releases its buffer.
	/// </summary>
	public BufferHandle Records;
	public int RecordsSlot, Entries, EntryMap, EntryRecords, Headers;

	/// <summary>Whether a setup has recorded the expand dispatch that writes its entry records.</summary>
	public bool EntryRecordsWritten;

	/// <summary>One mesh record per placement across the plan's LODs, with packed batch and element indices.</summary>
	public bool Packed;

	/// <summary>
	/// A forward plan that compacts: the prepass plan whose ids its records' entries name (<see cref="ResidentCullEntry.PrepassIds"/>).
	/// A view whose prepass draws with that plan lists from them in the same dispatch; any other reads its prepass's stamps.
	/// </summary>
	public GpuDrivenPlan IdsFrom;

	/// <summary>Replaced or dropped from its list's plans: no call finds it again.</summary>
	public volatile bool Retired;

	/// <summary>
	/// Last frame that validated the material and attribute versions and marked the geometry in use. Zero means
	/// unchecked.
	/// </summary>
	public uint CheckedFrame;
}

/// <summary>
/// A fingerprint of the pass inputs used by bucket checks. The first successful fingerprint stays immutable so workers
/// can match it without locking.
/// </summary>
internal sealed class GpuDrivenPlanReads
{
	public StringToken[] Combos, Integers, Hashed;
	public (SurfaceMaterial Material, SurfaceProgram Program)[] Surfaces;

	public int ValueCount => Combos.Length + Integers.Length + Hashed.Length;

	long[] first, recent;

	internal bool Matches( ReadOnlySpan<long> values )
	{
		var baseline = System.Threading.Volatile.Read( ref first );
		if ( baseline is null ) return false;
		if ( values.SequenceEqual( baseline ) ) return true;
		if ( System.Threading.Volatile.Read( ref recent ) is null ) return false;
		lock ( this ) return values.SequenceEqual( recent );
	}

	internal void Keep( ReadOnlySpan<long> values )
	{
		lock ( this )
		{
			if ( first is null )
			{
				System.Threading.Volatile.Write( ref first, values.ToArray() );
			}
			else if ( !values.SequenceEqual( first ) )
			{
				// A different pass can pass the full check too. Reuse this storage if the fingerprint changes again.
				if ( recent is null ) System.Threading.Volatile.Write( ref recent, values.ToArray() );
				else values.CopyTo( recent );
			}
		}
	}
}
