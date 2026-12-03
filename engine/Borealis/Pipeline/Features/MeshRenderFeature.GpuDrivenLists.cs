using System.Buffers;

namespace Borealis.Features;

/// <summary>
/// Faded, translucent and refraction draws skip the depth prepass, so their batches cannot use its visibility IDs.
/// Translucent colour draws preserve sorted order and split at the first frame-buffer copy.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>Whether this context draws <paramref name="list"/> GPU-driven: not while occlusion culls, which takes its runs' arguments.</summary>
	bool ListGpuDriven( GpuContext context, MeshRuns list )
	{
		if ( list is not (MeshRuns.Faded or MeshRuns.Translucent or MeshRuns.Refraction or MeshRuns.OverlayOpaque or MeshRuns.OverlayPrepass) || !context.GpuDriven || Occlusion is not null || overlayTransforms is null ) return false;
		var device = RenderHost.Current?.Device;
		return list switch
		{
			MeshRuns.Faded => device is { DrawsFadedGpuDriven: true },
			MeshRuns.OverlayOpaque or MeshRuns.OverlayPrepass => OverlayListsGpuDriven && device is { DrawsMeshesGpuDriven: true },
			_ => device is { DrawsTranslucentGpuDriven: true },
		};
	}

	/// <summary>
	/// Whether the opaque overlay lists (a view model's meshes, skinned ones included, and its overlay prepass) draw
	/// GPU-driven, unculled, as the faded and translucent lists do; off draws them CPU-driven (comparisons, tests).
	/// </summary>
	internal static bool OverlayListsGpuDriven = true;

	/// <summary>
	/// Use opaque-run eligibility and the current pass policy for frame-buffer readers.
	/// </summary>
	static bool ListTakes( in Run run, bool skinned, bool readers, bool shadow ) => TakesGpuDriven( run, skinned, shadow ) && (readers || !run.ReadsFrameBuffer);

	void DrawListGpuDriven( GpuContext context, ViewPass view, ReadOnlySpan<Run> runs, ReadOnlySpan<DrawItem> items, MeshLayer layer, ref RenderStats stats, MeshRuns list )
	{
		if ( items.IsEmpty ) return;

		// None of these lists is in the prepass
		var cutouts = context.CutoutsDepthDrawnFirst;
		context.CutoutsDepthDrawnFirst = false;
		try
		{
			DrawListGpuDrivenOf( context, view, runs, items, layer, ref stats, list );
		}
		finally
		{
			context.CutoutsDepthDrawnFirst = cutouts;
		}
	}

	void DrawListGpuDrivenOf( GpuContext context, ViewPass view, ReadOnlySpan<Run> runs, ReadOnlySpan<DrawItem> items, MeshLayer layer, ref RenderStats stats, MeshRuns list )
	{
		var skinned = RenderHost.Current?.Device is { DrawsSkinnedGpuDriven: true };
		var inOrder = list == MeshRuns.Translucent && !layer.Depth;
		var shadow = layer.LayerType == MeshLayerType.Shadow;
		var batches = ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Rent( items.Length );
		var taken = ArrayPool<int>.Shared.Rent( items.Length );
		var drawn = ArrayPool<bool>.Shared.Rent( items.Length );
		var left = ArrayPool<DrawItem>.Shared.Rent( items.Length );
		try
		{
			if ( !inOrder )
			{
				DrawCall( context, view, runs, items, layer, ref stats, list, skinned, false, list is (MeshRuns.Faded or MeshRuns.Refraction) && !NoGpuDrivenReaders, batches, taken, drawn, left );
				return;
			}

			// Split before the first frame-buffer reader so the copy includes all preceding draws.
			var readers = !NoGpuDrivenReaders;
			var copied = false;
			for ( int i = 0; i < items.Length; )
			{
				var j = i;
				while ( j < items.Length && !ListTakes( runs[items[j].Run], skinned, readers, shadow ) ) j++;
				if ( j > i ) DrawItems( context, view, runs, items[i..j], layer, ref stats, list );

				i = j;
				while ( j < items.Length && ListTakes( runs[items[j].Run], skinned, readers, shadow ) )
				{
					if ( !copied && runs[items[j].Run].ReadsFrameBuffer )
					{
						if ( j > i ) break;
						context.CopyFrameBuffer();
						copied = true;
					}

					j++;
				}

				if ( j > i ) DrawCall( context, view, runs, items[i..j], layer, ref stats, list, skinned, true, readers, batches, taken, drawn, left );
				i = j;
			}
		}
		finally
		{
			ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Return( batches, clearArray: true );
			ArrayPool<int>.Shared.Return( taken );
			ArrayPool<bool>.Shared.Return( drawn );
			ArrayPool<DrawItem>.Shared.Return( left );
		}
	}

	/// <summary>
	/// Submit eligible items and draw the remainder on the CPU-driven path. For ordered draws the device consumes a
	/// prefix, leaving the suffix in its original order.
	/// </summary>
	void DrawCall( GpuContext context, ViewPass view, ReadOnlySpan<Run> runs, ReadOnlySpan<DrawItem> items, MeshLayer layer, ref RenderStats stats, MeshRuns list, bool skinned, bool inOrder, bool readers,
		GpuContext.GpuDrivenBatch[] batches, int[] taken, bool[] drawn, DrawItem[] left )
	{
		var depth = layer.Depth;
		var forceDepthOnly = layer.ForceDepthFastPath;
		var shadow = layer.LayerType == MeshLayerType.Shadow;
		var count = 0;
		for ( int k = 0; k < items.Length; k++ )
		{
			ref readonly var run = ref runs[items[k].Run];
			if ( !ListTakes( run, skinned, readers, shadow ) || !TryBatchOf( run, items[k], depth, forceDepthOnly, out batches[count] ) )
			{
				if ( inOrder ) break;
				continue;
			}

			taken[count++] = k;
		}

		var drawnSpan = drawn.AsSpan( 0, count );
		drawnSpan.Clear();
		if ( count > 0 )
		{
			context.GpuDrivenInOrder = inOrder;
			try
			{
				context.DrawGpuDriven( layer.ShaderMode, batches.AsSpan( 0, count ), default, overlayTransforms, shadow ? view.DepthBias : 0, shadow ? view.SlopeScaledDepthBias : 0, drawnSpan, IdsCull( view, layer ) );
			}
			finally
			{
				context.GpuDrivenInOrder = false;
			}
		}

		// Keep ineligible and device-rejected items at opposite ends for the census. Ordered draws fall back from the
		// first missed item.
		var notTaken = 0;
		var deviceLeft = 0;
		var t = 0;
		var stoppedAt = -1;
		for ( int k = 0; k < items.Length; k++ )
		{
			var isTaken = t < count && taken[t] == k;
			if ( isTaken ) t++;
			if ( isTaken && drawnSpan[t - 1] && stoppedAt < 0 )
			{
				ref readonly var run = ref runs[items[k].Run];
				var triangles = (long)(run.Mesh.DrawsForLod( run.Lod )[items[k].Draw].IndexCount / 3) * run.Count;
				stats.DrawnTriangles += triangles;
				if ( shadow ) stats.ShadowDraws++;
				else if ( depth ) stats.DepthDraws++;
				else
				{
					if ( layer.LayerType == MeshLayerType.Translucent ) stats.TranslucentDraws++;
					stats.Draws++;
					stats.Instances += run.Count;
					stats.Triangles += triangles;
				}

				continue;
			}

			if ( inOrder )
			{
				stoppedAt = stoppedAt < 0 ? k : stoppedAt;
				continue;
			}

			if ( isTaken ) left[items.Length - ++deviceLeft] = items[k];
			else left[notTaken++] = items[k];
		}

		if ( stoppedAt >= 0 ) DrawItems( context, view, runs, items[stoppedAt..], layer, ref stats, list, left: true );
		if ( notTaken > 0 ) DrawItems( context, view, runs, left.AsSpan( 0, notTaken ), layer, ref stats, list );
		if ( deviceLeft > 0 ) DrawItems( context, view, runs, left.AsSpan( items.Length - deviceLeft, deviceLeft ), layer, ref stats, list, left: true );
	}

	/// <summary>The cull that has the overlay prepass's draws write their ids: none for other layers.</summary>
	GpuContext.GpuDrivenCull? IdsCull( ViewPass view, MeshLayer layer ) => layer.Runs == MeshRuns.OverlayPrepass ? Aggregates?.PrepassCull( view ) : null;

	bool CallbackStretchesGpuDriven( GpuContext context ) => context.GpuDriven && Occlusion is null && overlayTransforms is not null && RenderHost.Current?.Device is { DrawsMeshesGpuDriven: true };

	/// <summary>
	/// Submit consecutive eligible draws within the open callback, stopping before a colour draw that needs a frame
	/// copy. Return the end of the stretch and the length of its drawn prefix.
	/// </summary>
	int DrawCallbackStretch( GpuContext context, ViewPass view, ReadOnlySpan<Run> runs, ReadOnlySpan<DrawItem> items, int start, MeshLayer layer, ref RenderStats stats, bool skinned, out int drawnItems )
	{
		var depth = layer.Depth;
		var shadow = layer.LayerType == MeshLayerType.Shadow;
		var callbacks = runs[items[start].Run].Callbacks;
		var end = start + 1;
		while ( end < items.Length )
		{
			ref readonly var next = ref runs[items[end].Run];
			if ( next.Callbacks != callbacks || !DrawsGpuDriven( next, skinned, shadow ) || (next.ReadsFrameBuffer && !depth) ) break;
			end++;
		}

		drawnItems = 0;
		var count = end - start;
		var batches = ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Rent( count );
		var drawn = ArrayPool<bool>.Shared.Rent( count );
		try
		{
			var made = 0;
			while ( made < count && TryBatchOf( runs[items[start + made].Run], items[start + made], depth, layer.ForceDepthFastPath, out batches[made] ) ) made++;
			if ( made == 0 ) return end;

			var drawnSpan = drawn.AsSpan( 0, made );
			drawnSpan.Clear();
			context.GpuDrivenInOrder = true;
			try
			{
				context.DrawGpuDriven( layer.ShaderMode, batches.AsSpan( 0, made ), default, overlayTransforms, shadow ? view.DepthBias : 0, shadow ? view.SlopeScaledDepthBias : 0, drawnSpan, IdsCull( view, layer ) );
			}
			finally
			{
				context.GpuDrivenInOrder = false;
			}

			while ( drawnItems < made && drawnSpan[drawnItems] )
			{
				ref readonly var run = ref runs[items[start + drawnItems].Run];
				var triangles = (long)(run.Mesh.DrawsForLod( run.Lod )[items[start + drawnItems].Draw].IndexCount / 3) * run.Count;
				stats.DrawnTriangles += triangles;
				drawnItems++;
				if ( shadow ) stats.ShadowDraws++;
				else if ( depth ) stats.DepthDraws++;
				else
				{
					if ( layer.LayerType == MeshLayerType.Translucent ) stats.TranslucentDraws++;
					stats.Draws++;
					stats.Instances += run.Count;
					stats.Triangles += triangles;
				}
			}

			return end;
		}
		finally
		{
			ArrayPool<GpuContext.GpuDrivenBatch>.Shared.Return( batches, clearArray: true );
			ArrayPool<bool>.Shared.Return( drawn );
		}
	}
}
