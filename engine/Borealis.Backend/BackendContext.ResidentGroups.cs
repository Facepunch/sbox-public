using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Borealis.Backend;

internal sealed partial class BackendContext
{
	/// <summary>
	/// One 64-thread group in the expanded plan. A group spanning runs keeps its full reservation.
	/// The CPU can reject groups, but never selects individual LODs, occlusion or shadow receivers.
	/// </summary>
	internal struct ResidentGroup
	{
		public Vector3 Low, High;
		public float MaxRadiusSquared, FadeEnd, MaxLodSwitch;

		/// <summary>Its multi-draw, or -1 to keep its reservation in every view; its compacted one, or -1, and the slots it can take there.</summary>
		public int Run, CompactRun, CompactCount;
		public int HiZCount;
		public bool FadesLods;

		// HiZDeferred in gpu_driven_cull.slangh can defer only an ID draw with both visibility ranges.
		// Never assume a fragment was visible last frame: history can put any of these in phase two.
		public static bool CanDefer( in BatchRecord record ) => (record.Flags & (BatchNoHiZ | 7u)) == 1u
			&& record.FirstVisibility != GpuDrivenTables.NoVisibility && record.FirstVertexBit != GpuDrivenTables.NoVisibility;

		// MeshLod searches switches from coarse to fine. Passing even one coarser switch excludes
		// this batch, regardless of switch ordering. A mixed group must pass every owner's bound.
		public void IncludeLod( int lod, int levels, ReadOnlySpan<float> switches, ReadOnlySpan<float> scales, bool fades )
		{
			if ( float.IsPositiveInfinity( MaxLodSwitch ) ) return;
			FadesLods |= fades;
			if ( lod + 1 >= levels || lod + 1 >= switches.Length || !(switches[lod + 1] > 0) )
			{
				MaxLodSwitch = float.PositiveInfinity;
				return;
			}

			foreach ( var scale in scales )
			{
				var next = switches[lod + 1] * scale;
				// Negative scales force a particular LOD. Zero switches are ignored by the GPU.
				if ( !(next > 0) || !float.IsNormal( next ) )
				{
					MaxLodSwitch = float.PositiveInfinity;
					return;
				}
				MaxLodSwitch = MathF.Max( MaxLodSwitch, next );
			}
		}

		public readonly bool Outside( in GpuDrivenCull view, in GroupPlanes planes )
		{
			if ( planes.Outside( Low, High ) ) return true;

			if ( FadeEnd > 0 )
			{
				var x = MathF.Max( 0, MathF.Max( Low.x - view.LodCamera.x, view.LodCamera.x - High.x ) );
				var y = MathF.Max( 0, MathF.Max( Low.y - view.LodCamera.y, view.LodCamera.y - High.y ) );
				if ( x * x + y * y > FadeEnd * FadeEnd * 1.0001f ) return true;
			}

			// Only a potential fade owner can still draw the previous level (MeshLodKept).
			if ( (!FadesLods || view.FadeView is null) && MaxLodSwitch > 0 && float.IsFinite( MaxLodSwitch ) && planes.LodUnits > 0 )
			{
				var limit = MaxLodSwitch * planes.LodUnits;
				if ( view.LodTexels )
				{
					if ( limit < 1 ) return true;
				}
				else
				{
					// Keep the shader's near-camera special case (distance below 0.5).
					var origin = new Vector3( view.LodCamera.x, view.LodCamera.y, view.LodCamera.z );
					var squared = (Vector3.Max( Low, Vector3.Min( High, origin ) ) - origin).LengthSquared;
					if ( squared > 0.251f && squared > limit * limit ) return true;
				}
			}

			if ( view.KeepsSmallMeshes ) return false;
			var camera = view.CameraAndThreshold;
			if ( camera.w < 0 ) return MaxRadiusSquared < -camera.w;
			if ( camera.w <= 0 ) return false;
			var eye = new Vector3( camera.x, camera.y, camera.z );
			var nearest = Vector3.Max( Low, Vector3.Min( High, eye ) );
			return MaxRadiusSquared < MathF.Min( camera.w, 1 ) * (nearest - eye).LengthSquared;
		}
	}

	// Test the furthest box corner along each of the six plane normals together. The two unused lanes stay zero.
	internal readonly struct GroupPlanes
	{
		readonly Vector256<float> x, y, z, w;
		public readonly float LodUnits;

		public GroupPlanes( in GpuDrivenCull v )
		{
			x = Vector256.Create( v.Left.x, v.Right.x, v.Bottom.x, v.Top.x, v.Near.x, v.Far.x, 0, 0 );
			y = Vector256.Create( v.Left.y, v.Right.y, v.Bottom.y, v.Top.y, v.Near.y, v.Far.y, 0, 0 );
			z = Vector256.Create( v.Left.z, v.Right.z, v.Bottom.z, v.Top.z, v.Near.z, v.Far.z, 0, 0 );
			w = Vector256.Create( v.Left.w, v.Right.w, v.Bottom.w, v.Top.w, v.Near.w, v.Far.w, 0, 0 );

			// MeshLod compares the switch to 50 / pixels. In perspective that's at least
			// distance * tan(half FOV) * 100 / width. Pad the limit for CPU/GPU rounding.
			LodUnits = v.LodWidth > 0 && (v.LodTexels || v.LodCamera.w > 0)
				? v.LodWidth * 1.0001f / (v.LodTexels ? 50 : 100 * v.LodCamera.w) : 0;
		}

		public bool Outside( Vector3 low, Vector3 high )
		{
			var distance = Vector256.Max( x * low.x, x * high.x ) + Vector256.Max( y * low.y, y * high.y )
				+ Vector256.Max( z * low.z, z * high.z ) + w;
			return Vector256.LessThanAny( distance, Vector256<float>.Zero );
		}
	}

	/// <summary>Entries a plan needs before its views' regions shrink to the groups they can see. Settable for tests.</summary>
	internal static int ResidentGroupMinimum { get; set; } = 8192;

	/// <summary>
	/// Make bounds once in exactly the order PlanRecords expands. Plans drawn with task shaders keep the original
	/// layout. Small plans aren't worth an extra indirection.
	/// </summary>
	ResidentGroup[] ResidentGroups( ReadOnlySpan<GpuDrivenBatch> batches, uint[] records, int buckets, int written, bool meshTasks, bool shadow )
	{
		if ( written < ResidentGroupMinimum || meshTasks ) return null;
		var input = MemoryMarshal.Cast<uint, BatchRecord>( records.AsSpan() );
		foreach ( ref readonly var record in input )
			if ( (record.Flags & 4) != 0 ) return null;

		var groups = new ResidentGroup[(written + 63) / 64];
		int at = 0, batch = 0;
		for ( int b = 0; b < buckets; b++ )
		{
			var bucket = gpuDrivenBuckets[b];
			var bucketMeshlets = bucket.PrepassMeshlets || bucket.ShadowMeshlets;
			foreach ( var (_, index) in bucket.Batches )
			{
				ref readonly var record = ref input[batch++];

				// A map's fragments have no LODs or distance fade for the CPU to test
				var meshes = batches[index].Owner as ResidentMeshes;
				var aggregate = batches[index].Owner as AggregateObject;
				var centers = meshes is not null ? meshes.Centers : aggregate.Centers;
				var extents = meshes is not null ? meshes.Extents : aggregate.Extents;
				var count = (int)record.Count;

				// Slots its entries can take in the bucket's compacted multi-draws: 32-bit indices, then 16-bit meshlets
				var (compact, slots) = (-1, 0);
				if ( bucketMeshlets )
				{
					compact = (int)record.Moved + (cullRuns[(int)record.Run].Format == IndexFormat.UInt16 ? 1 : 0);
					slots = MeshletSlotsOf( batches[index], shadow );
				}
				else if ( (record.Flags & 2) != 0 ) (compact, slots) = ((int)record.Moved, 1);

				var fade = meshes is { FadesByDistance: true } ? meshes.Fade.End : float.PositiveInfinity;
				var canDefer = ResidentGroup.CanDefer( record );
				for ( int i = 0; i < count; )
				{
					ref var group = ref groups[at / 64];
					var end = Math.Min( count, i + 64 - (at & 63) );
					var low = centers[i] - extents[i];
					var high = centers[i] + extents[i];
					var radius = extents[i].LengthSquared;
					if ( (at & 63) == 0 )
					{
						group.Run = (int)record.Run;
						group.CompactRun = compact;
					}
					else
					{
						low = Vector3.Min( low, group.Low );
						high = Vector3.Max( high, group.High );
						radius = MathF.Max( radius, group.MaxRadiusSquared );
						if ( group.Run != record.Run || group.CompactRun != compact ) group.Run = -1;
					}

					if ( canDefer ) group.HiZCount += end - i;
					group.CompactCount += (end - i) * slots;
					if ( meshes is null ) group.MaxLodSwitch = float.PositiveInfinity;
					else group.IncludeLod( batches[index].Lod, meshes.LodCount, meshes.SwitchDistances, meshes.LodScales.AsSpan( i, end - i ), meshes.FadesLods );
					at += end - i;
					for ( i++; i < end; i++ )
					{
						var center = centers[i];
						var extent = extents[i];
						low = Vector3.Min( low, center - extent );
						high = Vector3.Max( high, center + extent );
						radius = MathF.Max( radius, extent.LengthSquared );
					}
					group.Low = low;
					group.High = high;
					group.MaxRadiusSquared = radius;
					group.FadeEnd = MathF.Max( group.FadeEnd, fade );
				}
			}
		}

		foreach ( ref var group in groups.AsSpan() )
		{
			var padding = 0.01f + MathF.Max( group.Low.Length, group.High.Length ) * 0.00001f;
			group.Low -= Vector3.One * padding;
			group.High += Vector3.One * padding;
			group.MaxRadiusSquared *= 1.0001f;
		}
		return groups;
	}

	/// <summary>
	/// Views one item of a dispatch culls: a bit each in the shader's group masks. A plan more views draw takes more items.
	/// Settable below that for tests.
	/// </summary>
	internal static int ResidentItemViews { get; set; } = 32;

	// Reused by this recording context. The upload and draw ranges belong to the frame and its assignments.
	readonly List<(uint First, uint Views)> residentDispatch = new();
	bool residentSupportsGroups;

	/// <summary>
	/// Build one table shared by the dispatch and the per-view output budgets. Each retained bit reserves the
	/// group's entries in the ordinary run and (for listing) in its bucket's fallback or compacted run.
	/// </summary>
	bool BudgetResidentGroups( ReadOnlySpan<ResidentAssignment> group, ReadOnlySpan<GpuDrivenCull> views, bool supported )
	{
		residentDispatch.Clear();
		var filter = false;
		foreach ( var work in group )
		{
			work.Budgeted = false;
			filter |= work.Plan.Groups is not null;
		}
		if ( !filter || !supported ) return false;

		Span<GroupPlanes> planes = stackalloc GroupPlanes[ResidentItemViews];
		var first = 0u;
		for ( int start = 0; start < group.Length; )
		{
			var plan = group[start].Plan;
			int end = start + 1;
			while ( end < group.Length && end - start < ResidentItemViews && ReferenceEquals( group[end].Plan, plan ) ) end++;
			var all = uint.MaxValue >> (32 - (end - start));
			if ( plan.Groups is null )
			{
				for ( int i = 0; i < plan.Entries; i += 64 ) residentDispatch.Add( (first + (uint)i, all) );
			}
			else
			{
				for ( int w = start; w < end; w++ )
				{
					planes[w - start] = new( views[group[w].ViewIndex] );
					group[w].BeginBudget();
				}
				for ( int i = 0; i < plan.Groups.Length; i++ )
				{
					ref readonly var block = ref plan.Groups[i];
					uint mask = all;
					if ( block.Run >= 0 )
					{
						for ( int w = start; w < end; w++ )
						{
							var work = group[w];
							if ( !block.Outside( views[work.ViewIndex], planes[w - start] ) ) continue;
							mask &= ~(1u << (w - start));
							work.Reject( block, Math.Min( 64, plan.Entries - i * 64 ) );
						}
					}

					if ( mask != 0 ) residentDispatch.Add( (first + (uint)i * 64, mask) );
				}
				for ( int w = start; w < end; w++ ) group[w].FinishBudget();
			}
			first += ((uint)plan.Entries + 63) & ~63u;
			start = end;
		}
		return true;
	}
}
