using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Cull placements of nonresident instanced meshes against the view. Visible placements at the same LOD form one
/// opaque run.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>What the feature keeps of each instanced object a frame, by world index.</summary>
	struct InstanceState
	{
		public InstancedMeshObject Object;

		/// <summary>The frame (<see cref="TransformBuffer.Generation"/>) its entries were found for, and their first slot.</summary>
		public int Generation, First;

		/// <summary>Per-placement LODs shared by views that use the root camera for LOD selection.</summary>
		public byte[] Lods;
		public int LodGeneration;
		public InstancedMeshObject.Placement Placement;
	}

	InstanceState[] instanceStates = [];

	// The world indices instanceStates holds an object at, and the world structure they were last checked against
	readonly List<int> instanceIndices = new();
	int instanceStructure;

	// Per-view scratch for grouping visible placements by LOD: each one drawn and its LOD, in placement order.
	const byte LodUnknown = 255;
	int[] visiblePlacements = [];
	byte[] visibleLods = [];
	uint[] instanceIds = [];
	int[] lodCounts = [], lodStarts = [];
	float[] lodScale = [], lodFallback = [];

	/// <summary>Number of placements rejected by CPU culling.</summary>
	internal int InstancesCulled { get; private set; }

	/// <summary>
	/// Let go of instanced objects no longer at their index once the world's objects change, so a removed one isn't kept.
	/// </summary>
	void ForgetInstanceStates( RenderWorld world )
	{
		if ( ReferenceEquals( world, preparedWorld ) && world.Structure == instanceStructure ) return;
		instanceStructure = world.Structure;

		var objects = world.Objects;
		for ( int i = instanceIndices.Count - 1; i >= 0; i-- )
		{
			var index = instanceIndices[i];
			if ( index < objects.Length && ReferenceEquals( objects[index], instanceStates[index].Object ) ) continue;

			instanceStates[index] = default;
			instanceIndices[i] = instanceIndices[^1];
			instanceIndices.RemoveAt( instanceIndices.Count - 1 );
		}
	}

	/// <summary>
	/// Append one opaque run per visible LOD and write the placement IDs after the view's existing IDs.
	/// </summary>
	void EmitInstances( RenderWorld world, ViewPass pass, TransformBuffer transforms, List<int> indices, List<Run> runs, Vector3 camera, float tanHalfFov, float screenWidth, in TextureSizes textures )
	{
		var objects = world.Objects;
		var shadow = pass.IsShadow;
		var frustum = pass.View.Frustum;
		var size = pass.KeepsSmallCasters ? default : SizeCull.ForPass( pass );
		var sphere = pass.LightSphere;
		var texels = pass.LodTexelsPerUnit;
		var splits = pass.SplitsLods;
		if ( instanceStates.Length < objects.Length ) Array.Resize( ref instanceStates, Math.Max( objects.Length, instanceStates.Length * 2 ) );

		bool canJoin = false;
		foreach ( var index in CollectionsMarshal.AsSpan( indices ) )
		{
			var obj = (InstancedMeshObject)objects[index];
			if ( obj.Mesh is not { IsSkinned: false } model || obj.Count == 0 || obj.LayerMatch != LayerMatch.None || (!shadow && !obj.GameLayers) ) continue;

			var placement = obj.Placed;
			var fade = obj.Fade;
			var count = placement.Centers.Length;
			ref var state = ref instanceStates[index];
			if ( state.Object is null )
			{
				instanceIndices.Add( index );
				state.Object = obj;
			}

			var lodCount = model.LodCount;

			// Texel-based shadow views choose their own LODs. Other views share root-camera LODs.
			byte[] lods = null;
			if ( texels <= 0 && lodCount > 1 )
			{
				if ( state.Lods is null || state.Lods.Length != count || !ReferenceEquals( state.Placement, placement ) || state.LodGeneration != transforms.Generation )
				{
					if ( state.Lods is null || state.Lods.Length != count ) state.Lods = new byte[count];
					Array.Fill( state.Lods, LodUnknown );
					state.Placement = placement;
					state.LodGeneration = transforms.Generation;
				}

				lods = state.Lods;
			}

			if ( visiblePlacements.Length < count )
			{
				visiblePlacements = new int[Math.Max( count, visiblePlacements.Length * 2 )];
				visibleLods = new byte[visiblePlacements.Length];
			}

			if ( lodCounts.Length < lodCount )
			{
				lodCounts = new int[lodCount];
				lodStarts = new int[lodCount];
				lodScale = new float[lodCount];
				lodFallback = new float[lodCount];
			}

			Array.Clear( lodCounts, 0, lodCount );
			Array.Fill( lodScale, -1.0f, 0, lodCount );
			Array.Clear( lodFallback, 0, lodCount );
			var centers = placement.Centers;
			var extents = placement.Extents;
			var scales = placement.Scales;
			var clusterCenters = placement.ClusterCenters;
			var clusterExtents = placement.ClusterExtents;
			var drawn = 0;
			for ( int c = 0; c < clusterCenters.Length; c++ )
			{
				var start = c * InstancedMeshObject.ClusterSize;
				var end = Math.Min( start + InstancedMeshObject.ClusterSize, count );

				var containment = frustum.Classify( clusterCenters[c], clusterExtents[c] );
				if ( containment == Culling.Containment.Outside ) continue;

				var inside = containment == Culling.Containment.Inside;
				for ( int i = start; i < end; i++ )
				{
					var center = centers[i];
					var extent = extents[i];
					if ( (!inside && !frustum.Intersects( center, extent )) || size.Culls( center, extent ) || (sphere is { } s && center.Distance( s.Center ) - extent.Length > s.Radius) ) continue;

					// CPU draws can't dither, so keep the first half of the fade as non-dithering GPU batches do.
					if ( fade.KeptAt( center, camera ) < 0.5f ) continue;

					var lod = 0;
					if ( lodCount > 1 )
					{
						if ( lods is null ) lod = model.LodForScreenSize( texels, scales[i] );
						else if ( lods[i] != LodUnknown ) lod = lods[i];
						else lods[i] = (byte)(lod = LodOf( model, center, scales[i], camera, tanHalfFov, screenWidth ));
					}

					// Animated LODs draw over the shadow cache. The cache draws the remaining LODs.
					if ( splits && !pass.DrawsLod( obj, lod ) ) continue;

					visiblePlacements[drawn] = i;
					visibleLods[drawn] = (byte)lod;
					lodCounts[lod]++;
					textures.AccumulateObject( center, extent, ref lodScale[lod], ref lodFallback[lod], scales[i] );
					drawn++;
				}
			}

			InstancesCulled += count - drawn;
			if ( drawn == 0 ) continue;

			// Only drawn objects keep their run, so one no view draws gives it back (TransformBuffer.SlotLifetime)
			var first = FirstSlot( obj, index, world, transforms );

			if ( instanceIds.Length < drawn ) instanceIds = new uint[Math.Max( drawn, instanceIds.Length * 2 )];
			var at = 0;
			for ( int lod = 0; lod < lodCount; lod++ )
			{
				lodStarts[lod] = at;
				at += lodCounts[lod];
			}

			var per = obj.EntriesPerInstance;
			for ( int k = 0; k < drawn; k++ )
			{
				instanceIds[lodStarts[visibleLods[k]]++] = (uint)(first + visiblePlacements[k] * per);
			}

			at = 0;
			for ( int lod = 0; lod < lodCount; lod++ )
			{
				var length = lodCounts[lod];
				if ( length == 0 ) continue;

				var bin = BinFor( new BinKey( model, lod, null, false, DrawFilter.Opaque, null, null, null, false, false, false, null, false, false ) );
				bin.Used = mainPrepares;
				var ids = instanceIds.AsSpan( at, length );
				int start;
				if ( bin.Tinted )
				{
					// A block of ids per draw, each draw's own tint entry
					start = transforms.InstanceCount;
					var offset = model.TintOffsetForLod( lod );
					var lodDraws = model.DrawsForLod( lod ).Length;
					for ( int d = 0; d < lodDraws; d++ )
					{
						foreach ( var id in ids ) transforms.AddInstance( (int)id + offset + d );
					}
				}
				else
				{
					start = transforms.AddInstances( ids );
				}

				// Only join split tiles: ordinary runs each get their own cull workgroup. Tints need an ID block per draw.
				bool grouped = obj.InstanceGroup.HasValue && !bin.Tinted;
				if ( grouped && canJoin && runs[^1] is var last && last.Bin == bin && last.FirstInstance + last.Count == start )
				{
					runs[^1] = last with
					{
						Count = last.Count + length,
						TextureScale = MathF.Max( last.TextureScale, lodScale[lod] ),
						TextureFallback = MathF.Max( last.TextureFallback, lodFallback[lod] )
					};
				}
				else
				{
					runs.Add( new Run( bin, start, length, -1, lodScale[lod], lodFallback[lod] ) );
				}
				canJoin = grouped;
				at += length;
			}
		}
	}

	/// <summary>
	/// Resolve transform slots once per object per frame. Use frame entries until the object has a persistent run.
	/// </summary>
	int FirstSlot( InstancedMeshObject obj, int index, RenderWorld world, TransformBuffer transforms )
	{
		ref var state = ref instanceStates[index];
		if ( state.Generation == transforms.Generation ) return state.First;

		var first = transforms.KeptRunFor( index, obj, obj.RunLength, world.EntryVersions[index], out var write );
		if ( first >= 0 )
		{
			if ( write ) obj.WriteEntries( transforms, first, true );
		}
		else
		{
			first = transforms.FrameBase + transforms.Count;
			obj.WriteEntries( transforms, first, false );
		}

		state.Generation = transforms.Generation;
		state.First = first;
		return first;
	}

	/// <summary>
	/// The LOD of a placement with this scale at <paramref name="center"/>, as <see cref="ChooseLod"/> picks a mesh's.
	/// </summary>
	internal static int LodOf( RenderMesh model, Vector3 center, float scale, Vector3 camera, float tanHalfFov, float screenWidth )
	{
		var screenSize = LodScreenSize( center, camera, tanHalfFov );
		return model.LodForScreenSize( screenSize * screenWidth, scale );
	}
}
