using System.Buffers;
using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Submit static overlays one render order at a time, interleaving resident and view-local orders. Within an order
/// the device groups by pipeline, then the CPU-driven path draws the remaining overlays.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>The frame's transforms, from the last <see cref="Prepare"/>, which the overlays' GPU-driven call reads instances from.</summary>
	TransformBuffer overlayTransforms;

	/// <summary>
	/// Keep a GPU-driven overlay layer in one segment so workers cannot split a render order. Custom objects and
	/// callbacks require main-thread recording.
	/// </summary>
	bool OverlaysOneRun( ViewPass view, MeshLayer layer, RunLists lists ) => layer.Runs == MeshRuns.StaticOverlay && Occlusion is null && overlayTransforms is not null
		&& RenderHost.Current?.Device is { DrawsOverlaysGpuDriven: true } && (lists.Custom & MeshRuns.StaticOverlay) == 0 && (lists.Callbacks & MeshRuns.StaticOverlay) == 0
		&& (lists.StaticOverlay.Count > 0 || Aggregates?.ResidentOverlays( view ) is { Count: > 0 }) && lists.OverlayOrders.Count == lists.StaticOverlay.Count;

	/// <summary>Weight the single overlay run by its draw workload for segment planning.</summary>
	internal override void RunWeights( ViewPass view, MeshLayer layer, Span<int> weights )
	{
		var lists = view.State<RunLists>( this );
		if ( weights.Length == 1 && OverlaysOneRun( view, layer, lists ) )
		{
			// Use the same resident batch weighting as aggregates.
			var listed = 0;
			if ( Aggregates?.ResidentOverlays( view ) is { } orders )
			{
				foreach ( var order in orders ) listed += order.Device.Length;
			}

			weights[0] = Math.Max( lists.ItemsByBit[System.Numerics.BitOperations.TrailingZeroCount( (uint)MeshRuns.StaticOverlay )].Count + listed / AggregateRenderFeature.ResidentWeightDivisor, 1 );
			return;
		}

		weights.Fill( 1 );
	}

	/// <summary>
	/// Each run contains consecutive entries in the sorted bucket, so its first key gives the render order.
	/// </summary>
	static void RenderOrders( Bucket bucket, List<Run> runs, List<int> orders )
	{
		orders.Clear();
		var entry = 0;
		foreach ( var run in CollectionsMarshal.AsSpan( runs ) )
		{
			if ( entry >= bucket.Count )
			{
				orders.Clear();
				return;
			}

			orders.Add( (int)(uint)(bucket.Keys[entry] >> 32) ^ int.MinValue );
			entry += Math.Max( run.Count, 1 );
		}
	}

	/// <summary>
	/// Merge resident and view-local overlays by render order. Submit the GPU-driven call before its CPU-driven fallback.
	/// </summary>
	void DrawOverlays( GpuContext context, ViewPass view, RunLists lists, MeshLayer layer, ref RenderStats stats )
	{
		using var zone = Zones.OverlayDraw.Start();
		var bit = System.Numerics.BitOperations.TrailingZeroCount( (uint)MeshRuns.StaticOverlay );
		var runs = CollectionsMarshal.AsSpan( lists.ByBit[bit] );
		ReadOnlySpan<DrawItem> items = CollectionsMarshal.AsSpan( lists.ItemsByBit[bit] );
		var orders = lists.OverlayOrders;
		if ( !context.GpuDriven )
		{
			DrawItems( context, view, runs, items, layer, ref stats, MeshRuns.StaticOverlay );
			return;
		}

		var listed = Aggregates?.ResidentOverlays( view );
		var nextListed = 0;
		var listedCount = listed?.Count ?? 0;
		if ( items.IsEmpty )
		{
			while ( nextListed < listedCount ) Aggregates.DrawOverlayOrder( context, view, listed[nextListed++], layer, ref stats );
			return;
		}

		var batches = ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Rent( items.Length );
		var taken = ArrayPool<int>.Shared.Rent( items.Length );
		var drawn = ArrayPool<bool>.Shared.Rent( items.Length );
		var left = ArrayPool<DrawItem>.Shared.Rent( items.Length );
		try
		{
			for ( int i = 0; i < items.Length; )
			{
				var order = orders[items[i].Run];
				var j = i + 1;
				while ( j < items.Length && orders[items[j].Run] == order ) j++;

				// Draw resident orders first on a tie, before their view-local fallback draws.
				var alsoListed = false;
				while ( nextListed < listedCount && listed[nextListed].RenderOrder <= order )
				{
					alsoListed |= listed[nextListed].RenderOrder == order;
					Aggregates.DrawOverlayOrder( context, view, listed[nextListed++], layer, ref stats );
				}

				var count = 0;
				for ( int k = i; k < j; k++ )
				{
					if ( OverlayBatch( runs, items[k], layer ) is not { } batch ) continue;
					batches[count] = batch;
					taken[count++] = k;
				}

				var drawnSpan = drawn.AsSpan( 0, count );
				drawnSpan.Clear();
				if ( count > 0 ) context.DrawGpuDriven( layer.ShaderMode, batches.AsSpan( 0, count ), default, overlayTransforms, 0, 0, drawnSpan );

				// Rebuild a resident order next frame if the device accepts a view-local draw at that order.
				if ( alsoListed && drawnSpan.IndexOf( true ) >= 0 ) Aggregates.OverlaysStale();

				var leftCount = 0;
				var t = 0;
				for ( int k = i; k < j; k++ )
				{
					var isTaken = t < count && taken[t] == k;
					if ( isTaken && drawnSpan[t++] )
					{
						ref readonly var run = ref runs[items[k].Run];
						var triangles = (long)(run.Mesh.DrawsForLod( run.Lod )[items[k].Draw].IndexCount / 3) * run.Count;
						stats.DrawnTriangles += triangles;
						stats.Draws++;
						stats.Instances += run.Count;
						stats.Triangles += triangles;
						continue;
					}

					left[leftCount++] = items[k];
				}

				if ( leftCount > 0 ) DrawItems( context, view, runs, left.AsSpan( 0, leftCount ), layer, ref stats, MeshRuns.StaticOverlay );
				i = j;
			}

			while ( nextListed < listedCount ) Aggregates.DrawOverlayOrder( context, view, listed[nextListed++], layer, ref stats );
		}
		finally
		{
			ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Return( batches, clearArray: true );
			ArrayPool<int>.Shared.Return( taken );
			ArrayPool<bool>.Shared.Return( drawn );
			ArrayPool<DrawItem>.Shared.Return( left );
		}
	}

	/// <summary>Return a GPU batch using the run's material and lighting, or null for a CPU-driven draw.</summary>
	GpuContext.GpuDrivenBatch? OverlayBatch( ReadOnlySpan<Run> runs, DrawItem item, MeshLayer layer )
	{
		ref readonly var run = ref runs[item.Run];
		if ( run.Custom is not null || run.Callbacks is not null || run.Skinned || run.Deformed || run.Morphable || run.ReadsFrameBuffer || run.CullDraw >= 0 || run.Attributes is not null ) return null;

		ref readonly var draw = ref run.Mesh.DrawsForLod( run.Lod )[item.Draw];
		var material = MaterialFor( run, draw, false, layer.ForceDepthFastPath, out var strip );
		if ( material is null ) return null;

		var probe = run.Probe is null || !RenderMesh.ReadsLightProbe( draw, material ) ? null : run.Probe;
		var lighting = draw.Lightmapped ? run.Lightmap : probe;
		var first = run.FirstInstance + (run.Tinted ? item.Draw * run.Count : 0);
		return new GpuContext.GpuDrivenBatch( material, run.Mesh, draw, lighting, strip, -1, run.Count, first, (long)(draw.IndexCount / 3) * run.Count, null, Instances: true );
	}
}
