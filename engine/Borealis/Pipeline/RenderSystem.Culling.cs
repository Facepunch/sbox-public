namespace Borealis;

/// <summary>
/// Shared main/shadow-view culling and object-to-feature lookup.
/// </summary>
public sealed partial class RenderSystem
{
	readonly List<int> candidates = new();
	bool occlusionWanted;

	/// <summary>Whether this frame's main view leaves occlusion to the device's Hi-Z (<see cref="GpuDevice.CullsOcclusionGpuDriven"/>) rather than the CPU culler.</summary>
	internal bool HiZCulls { get; private set; }

	/// <summary>
	/// Collect visible objects for the main view.
	/// </summary>
	internal void Collect( RenderWorld world, RenderView view, ref RenderStats stats )
	{
		frame.World = world;
		frame.View = view;
		frame.Settings = FrameSettings.Of( Host );
		// A nested view must not update animation state its parent is reading.
		if ( world.Rendering <= 1 )
		{
			using var animation = Zones.CollectAnimation.Start();
			world.ResolveAnimation();
		}

		// The frame's moves into the trees, before its views query them side by side
		using ( Zones.TreeSettle.Start() ) world.SettleTrees();

		mainPass.Reset( features.Count );
		mainPass.View = view;
		mainPass.Root = view;
		mainPass.World = world;

		// Keep size-culled meshes for the diagnostic view so it can colour them by reason.
		mainPass.CullReasons = null;
		var reasons = (frame.DebugViews & DebugViews.CullReasons) != 0 && !isSkybox;
		if ( reasons )
		{
			if ( cullReasons.Length < world.Objects.Length ) cullReasons = new byte[world.Objects.Length];
			Array.Clear( cullReasons );
			mainPass.CullReasons = cullReasons;
		}

		// Freeze and debug use a separate GPU occlusion pass with candidates collected on the CPU.
		var asked = frame.Settings.OcclusionCulling && DepthPrepass && !isSkybox && !view.Capture;
		HiZCulls = asked && RenderHost.Current?.Device is { CullsOcclusionGpuDriven: true };
		occlusionWanted = asked && (!HiZCulls || frame.Settings.OcclusionFrozen || frame.Settings.OcclusionDebugView != OcclusionDebugView.Off);
		if ( occlusionWanted ) HiZCulls = false;

		// Start the frame's transforms here if the GPU will cull the resident list instead of Collect.
		collectedResident = CollectSkipsResident && !reasons && frame.DebugViews == DebugViews.None && !occlusionWanted;
		if ( collectedResident )
		{
			using var resident = Zones.CollectResident.Start();
			transforms.World = world;
			transforms.Clear();
			mainPass.ResidentHolds = aggregates.CollectHolds( world, mainPass, transforms );
			mainPass.TreeKept = aggregates.CollectTreeKept( world, mainPass );
		}

		var inFrustum = FindCandidates( world, mainPass, candidates, out var inTree, out var rejected, sizeCull: !reasons );
		stats.ObjectsSizeCulled += rejected;
		if ( reasons ) stats.ObjectsFrustumCulled += world.Count - candidates.Count;

		using var cull = Zones.CollectCull.Start();
		var typeFeatures = PrepareCullFeatures( world );
		if ( ParallelRecording && candidates.Count >= MinParallelCullCandidates && JobDispatcher.MaxDegreeOfParallelism > 1 )
			CullInChunks( world, mainPass, candidates, inTree, inFrustum, typeFeatures, ref stats );
		else
			Cull( world, mainPass, candidates, inTree, inFrustum, typeFeatures, ref stats );
	}

	/// <summary>
	/// Skip resident objects during main-view collection unless diagnostics or the separate GPU occlusion pass need them.
	/// <c>-collect-resident</c> disables this shortcut.
	/// </summary>
	internal static bool CollectSkipsResident { get; set; } = true;

	/// <summary>Whether this frame's collect left resident objects out, having begun the frame's transforms.</summary>
	bool collectedResident;

	/// <summary>
	/// Minimum candidate count for parallel main-view culling.
	/// </summary>
	internal static int MinParallelCullCandidates { get; set; } = 4096;

	// The main view's cull reasons, by world index, while the cull reasons view is on
	byte[] cullReasons = [];

	// Candidates in each chunk of a split cull; enough chunks that threads finishing early can take another
	const int CullChunkCandidates = 1024;

	// Each chunk's visible objects by feature, and its counts, merged in candidate order after
	List<int>[][] chunkVisible = [];
	RenderStats[] chunkStats = [];
	(RenderWorld World, ViewPass Pass, List<int> Candidates, int InTree, bool InFrustum, int[] TypeFeatures) chunkCull;

	/// <summary>
	/// Cull into per-chunk lists and merge in candidate order to preserve serial draw order.
	/// </summary>
	void CullInChunks( RenderWorld world, ViewPass pass, List<int> candidates, int inTree, bool inFrustum, int[] typeFeatures, ref RenderStats stats )
	{
		var chunks = (candidates.Count + CullChunkCandidates - 1) / CullChunkCandidates;
		if ( chunkVisible.Length < chunks )
		{
			var old = chunkVisible.Length;
			Array.Resize( ref chunkVisible, chunks );
			Array.Resize( ref chunkStats, chunks );
			for ( int c = old; c < chunks; c++ ) chunkVisible[c] = [];
		}

		for ( int c = 0; c < chunks; c++ )
		{
			if ( chunkVisible[c].Length < features.Count )
			{
				var old = chunkVisible[c].Length;
				Array.Resize( ref chunkVisible[c], features.Count );
				for ( int f = old; f < features.Count; f++ ) chunkVisible[c][f] = new List<int>();
			}

			for ( int f = 0; f < features.Count; f++ ) chunkVisible[c][f].Clear();
			chunkStats[c] = default;
		}

		chunkCull = (world, pass, candidates, inTree, inFrustum, typeFeatures);
		JobDispatcher.For( chunks, this, static ( system, c ) =>
		{
			using var rendering = RenderHost.Rendering( system.Host );
			var (world, pass, candidates, inTree, inFrustum, typeFeatures) = system.chunkCull;
			var start = c * CullChunkCandidates;
			var end = Math.Min( start + CullChunkCandidates, candidates.Count );
			system.CullRange( world, pass, candidates, start, end, inTree, inFrustum, typeFeatures, system.chunkVisible[c], ref system.chunkStats[c] );
		}, itemsPerBatch: 1 );
		chunkCull = default;

		for ( int f = 0; f < features.Count; f++ )
		{
			var visible = pass.Visible( features[f] );
			for ( int c = 0; c < chunks; c++ ) visible.AddRange( chunkVisible[c][f] );
		}

		for ( int c = 0; c < chunks; c++ )
		{
			stats.ObjectsSizeCulled += chunkStats[c].ObjectsSizeCulled;
			stats.ObjectsVisible += chunkStats[c].ObjectsVisible;
			stats.ObjectsTagCulled += chunkStats[c].ObjectsTagCulled;
			stats.ObjectsBoxCulled += chunkStats[c].ObjectsBoxCulled;
			stats.ObjectsFrustumCulled += chunkStats[c].ObjectsFrustumCulled;
		}
	}

	/// <summary>
	/// Query the tree, then append non-tree objects. Entries encode (world index &lt;&lt; 1) | contained.
	/// The containment bit refers to the frustum when this returns true, and the light sphere otherwise.
	/// Only the first <paramref name="inTree"/> entries undergo size culling. Subtree rejections may include off-screen objects.
	/// </summary>
	internal static bool FindCandidates( RenderWorld world, ViewPass pass, List<int> candidates, out int inTree, out int rejected, bool sizeCull = true )
	{
		candidates.Clear();
		if ( pass.StaticFilter == StaticFilter.Nothing )
		{
			(inTree, rejected) = (0, 0);
			return true;
		}

		var size = sizeCull && !pass.KeepsSmallCasters ? SizeCull.ForPass( pass ) : default;

		// Avoid traversing static objects for dynamic-only shadows.
		var tree = pass.StaticFilter is StaticFilter.NoStatic or StaticFilter.SettledNoStatic or StaticFilter.Unsettled ? world.DynamicTree : world.Tree;

		using var zone = Zones.TreeQuery.Start();
		bool inFrustum;
		if ( pass.LightSphere is { } sphere )
		{
			var query = new SpatialTree.SphereQuery { Center = sphere.Center, Radius = sphere.Radius, Size = size };
			tree.QueryClassified( ref query, candidates, out rejected, pass.TreeKept );
			inFrustum = false;
		}
		else
		{
			var query = new SpatialTree.FrustumQuery { Frustum = pass.View.Frustum, Size = size };
			tree.QueryClassified( ref query, candidates, out rejected, pass.TreeKept );
			inFrustum = true;
		}

		// Non-tree casters are kept separately so each shadow face can skip lights, probes and decals.
		inTree = candidates.Count;
		candidates.AddRange( world.UnculledCandidates( pass.IsShadow && pass.CullReasons is null ) );

		return inFrustum;
	}

	// HasExcludedShadowCaster's answer kept between frames: by object index whether it's an excluded caster, and how many
	// are. Objects that move count as changes every frame, so only those changed since the last check are looked at again;
	// the world's structure, the view's tags or sub-worlds, or the features changing look at them all
	bool[] excludedCasters = [];
	int excludedCasterCount;
	RenderWorld excludedWorld;
	int excludedStructure = -1, excludedFeatureCount;
	long excludedChanges;
	uint[] excludedTags = [], excludedRenderTags = [];
	ulong excludedSubWorlds;

	/// <summary>
	/// Whether removing the view's exclusion tags could add a caster to its local shadow maps. Check the whole world,
	/// not the visible list: a light's map can hold casters outside the main view's frustum.
	/// </summary>
	internal bool HasExcludedShadowCaster( RenderWorld world, RenderView view )
	{
		var full = !ReferenceEquals( excludedWorld, world ) || excludedStructure != world.Structure || excludedFeatureCount != features.Count
			|| excludedSubWorlds != view.SubWorlds || !excludedTags.AsSpan().SequenceEqual( view.ExcludeTags ) || !excludedRenderTags.AsSpan().SequenceEqual( view.RenderTags );
		if ( !full && excludedChanges == world.Changes ) return excludedCasterCount > 0;

		var objects = world.Objects;
		if ( full )
		{
			if ( excludedCasters.Length < objects.Length ) excludedCasters = new bool[Math.Max( objects.Length, excludedCasters.Length * 2 )];
			excludedCasters.AsSpan().Clear();
			excludedCasterCount = 0;
			(excludedWorld, excludedStructure, excludedFeatureCount, excludedSubWorlds) = (world, world.Structure, features.Count, view.SubWorlds);
			if ( !excludedTags.AsSpan().SequenceEqual( view.ExcludeTags ) ) excludedTags = [.. view.ExcludeTags];
			if ( !excludedRenderTags.AsSpan().SequenceEqual( view.RenderTags ) ) excludedRenderTags = [.. view.RenderTags];
		}

		var subWorlds = world.SubWorlds;
		var types = world.ObjectTypeIndices;
		var changedAt = world.ChangedAt;
		var typeFeatures = PrepareCullFeatures( world );
		for ( int i = 0; i < objects.Length; i++ )
		{
			if ( !full && changedAt[i] <= excludedChanges ) continue;

			var obj = objects[i];
			var feature = typeFeatures[types[i]];
			var excluded = view.ShowsSubWorld( subWorlds[i] ) && view.ExcludesTags( obj.Tags, obj.IsWorld ) && view.IncludesTags( obj.Tags, obj.IsWorld )
				&& feature >= 0 && features[feature].DrawsShadows && features[feature].CastsShadow( obj );
			if ( excluded == excludedCasters[i] ) continue;

			excludedCasters[i] = excluded;
			excludedCasterCount += excluded ? 1 : -1;
		}

		excludedChanges = world.Changes;
		return excludedCasterCount > 0;
	}

	/// <summary>
	/// Filter candidates by frustum, root-view size and tags, then feature support.
	/// Shadow views also apply caster and static filters. With <see cref="ViewPass.CullReasons"/>, meshes culled for their
	/// size or tags are kept with their reason, and not counted visible.
	/// </summary>
	internal void Cull( RenderWorld world, ViewPass pass, List<int> candidates, int inTree, bool inFrustum, int[] typeFeatures, ref RenderStats stats )
		=> CullRange( world, pass, candidates, 0, candidates.Count, inTree, inFrustum, typeFeatures, pass.VisibleByFeature, ref stats );

	/// <summary>Cull a shadow view without collecting main-view statistics.</summary>
	internal void CullShadow( RenderWorld world, ViewPass pass, List<int> candidates, int inTree, bool inFrustum, int[] typeFeatures )
		=> CullRange( world, pass, candidates, 0, candidates.Count, inTree, inFrustum, typeFeatures, pass.VisibleByFeature,
			ref System.Runtime.CompilerServices.Unsafe.NullRef<RenderStats>() );

	/// <summary>
	/// <see cref="Cull"/> candidates [<paramref name="start"/>, <paramref name="end"/>) into <paramref name="visible"/>, by
	/// feature index.
	/// </summary>
	void CullRange( RenderWorld world, ViewPass pass, List<int> candidates, int start, int end, int inTree, bool inFrustum, ReadOnlySpan<int> typeFeatures, List<int>[] visible, ref RenderStats stats )
	{
		var countStats = !System.Runtime.CompilerServices.Unsafe.IsNullRef( ref stats );
		var frustum = pass.View.Frustum;
		var root = pass.Root;
		var sizeCull = pass.KeepsSmallCasters ? default : SizeCull.ForPass( pass );
		var shadow = pass.IsShadow;
		var filter = pass.StaticFilter;
		var objects = world.Objects;
		var centers = world.BoundsCenter;
		var extents = world.BoundsExtents;
		var subWorlds = world.SubWorlds;
		var reasons = pass.CullReasons;
		var members = pass.ResidentMembers;
		var holds = pass.ResidentHolds;
		var boxes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan( world.CullingBoxes );
		var receivers = shadow && pass.HasReceivers;

		var types = world.ObjectTypeIndices;
		var entries = System.Runtime.InteropServices.CollectionsMarshal.AsSpan( candidates );
		for ( int k = start; k < end; k++ )
		{
			var entry = entries[k];
			var i = entry >> 1;

			// Drawn from the main view's resident list
			if ( holds is not null && i < holds.Length && holds[i] ) continue;

			// Drawn from the view's resident list (its query leaves most of these out already)
			if ( members is not null && i < members.Length && members[i] != 0 ) continue;

			if ( !(inFrustum && (entry & 1) != 0) && !frustum.Intersects( centers[i], extents[i] ) )
			{
				if ( countStats && reasons is not null ) stats.ObjectsFrustumCulled++;
				continue;
			}

			// A sun cascade's caster whose shadow reaches no pixel that reads the cascade
			if ( receivers && !pass.Receivers.MayShadow( centers[i], extents[i] ) ) continue;

			// Size-cull tree entries before accessing objects.
			var reason = CullReason.None;
			if ( k < inTree && sizeCull.Culls( centers[i], extents[i] ) )
			{
				if ( countStats ) stats.ObjectsSizeCulled++;
				if ( reasons is null ) continue;
				reason = CullReason.Size;
			}

			if ( !root.ShowsSubWorld( subWorlds[i] ) ) continue;
			var obj = objects[i];
			if ( reason == CullReason.None && !root.ShowsShown( obj ) )
			{
				if ( countStats ) stats.ObjectsTagCulled++;
				if ( reasons is null ) continue;
				reason = CullReason.Tags;
			}

			if ( boxes.Length > 0 && CullingBox.CullsObject( obj ) && CullingBox.Culls( boxes, centers[i], extents[i] ) )
			{
				if ( countStats ) stats.ObjectsBoxCulled++;
				continue;
			}

			var feature = typeFeatures[types[i]];
			if ( feature < 0 ) continue;
			var f = features[feature];

			// Only meshes are drawn anyway: a culled light or probe would change what the visible ones look like
			if ( reason != CullReason.None )
			{
				if ( obj is not MeshObject ) continue;
				reasons[i] = (byte)reason;
				visible[feature].Add( i );
				continue;
			}

			if ( shadow )
			{
				if ( !f.DrawsShadows || !f.CastsShadow( obj ) ) continue;
				// A static caster that animates vertices is drawn live: never in a cache, the sun's settled far cascade included
				if ( filter == StaticFilter.NoStatic && obj.CachesAsStatic ) continue;
				if ( filter >= StaticFilter.Settled && !TakesCaster( pass, filter, obj, world.MovedStamps[i] ) ) continue;
			}

			visible[feature].Add( i );
			if ( countStats ) stats.ObjectsVisible++;
		}
	}

	/// <summary>
	/// Cull cube faces from one light-sphere query, sharing all tests except frustum intersection.
	/// Returns false before culling if the faces need different filters or cannot fit in the face mask.
	/// </summary>
	internal bool CullGroup( RenderWorld world, List<ViewPass> passes, int first, int end, List<int> candidates, int inTree, int[] typeFeatures )
	{
		var pass = passes[first];
		if ( end - first > 32 || !pass.IsShadow || pass.CullReasons is not null || pass.LightSphere is null ) return false;
		for ( int p = first + 1; p < end; p++ )
		{
			var other = passes[p];
			if ( !other.IsShadow || other.Root != pass.Root || other.StaticFilter != pass.StaticFilter || other.ResidentMembers != pass.ResidentMembers
				|| other.ResidentHolds != pass.ResidentHolds || other.TexelSized != pass.TexelSized || other.CullReasons is not null
				|| other.LightSphere != pass.LightSphere || other.SplitsLods != pass.SplitsLods || other.SettledStamp != pass.SettledStamp
				|| other.RestlessStamp != pass.RestlessStamp || other.NewlySettled != pass.NewlySettled ) return false;
		}

		var root = pass.Root;
		var sizeCull = pass.KeepsSmallCasters ? default : SizeCull.ForPass( pass );
		var filter = pass.StaticFilter;
		var objects = world.Objects;
		var centers = world.BoundsCenter;
		var extents = world.BoundsExtents;
		var subWorlds = world.SubWorlds;
		var members = pass.ResidentMembers;
		var holds = pass.ResidentHolds;
		var boxes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan( world.CullingBoxes );
		var types = world.ObjectTypeIndices;

		var entries = System.Runtime.InteropServices.CollectionsMarshal.AsSpan( candidates );
		for ( int k = 0; k < entries.Length; k++ )
		{
			var i = entries[k] >> 1;
			if ( holds is not null && i < holds.Length && holds[i] ) continue;
			if ( members is not null && i < members.Length && members[i] != 0 ) continue;
			if ( k < inTree && sizeCull.Culls( centers[i], extents[i] ) ) continue;
			if ( !root.ShowsSubWorld( subWorlds[i] ) ) continue;
			var obj = objects[i];
			if ( !root.ShowsShown( obj ) ) continue;
			if ( boxes.Length > 0 && CullingBox.CullsObject( obj ) && CullingBox.Culls( boxes, centers[i], extents[i] ) ) continue;

			var feature = typeFeatures[types[i]];
			if ( feature < 0 ) continue;
			var f = features[feature];
			if ( !f.DrawsShadows || !f.CastsShadow( obj ) ) continue;
			if ( filter == StaticFilter.NoStatic && obj.CachesAsStatic ) continue;

			// The faces it's in, before the settled filter, which counts what it takes
			var faces = 0u;
			for ( int p = first; p < end; p++ )
			{
				if ( passes[p].View.Frustum.Intersects( centers[i], extents[i] ) ) faces |= 1u << (p - first);
			}

			if ( faces == 0 ) continue;
			if ( filter >= StaticFilter.Settled && !TakesCaster( pass, filter, obj, world.MovedStamps[i] ) ) continue;

			for ( int p = first; p < end; p++ )
			{
				if ( (faces & (1u << (p - first))) != 0 ) passes[p].VisibleByFeature[feature].Add( i );
			}
		}

		return true;
	}

	/// <summary>
	/// Split partially animated casters between cached and live draws when the shadow view selects LODs by texel size.
	/// </summary>
	static bool TakesCaster( ViewPass pass, StaticFilter filter, RenderObject obj, ulong moved )
	{
		if ( !DrawnLive( pass, obj ) ) return TakesSettled( pass, filter, obj.IsStatic, moved );
		return filter == StaticFilter.Unsettled || (pass.SplitsLods && obj.AnimatesVertices && !obj.AnimatesAllLods);
	}

	/// <summary>
	/// Animated vertices require live draws. Local shadows also draw dynamic custom objects live because their geometry can change without moving.
	/// </summary>
	static bool DrawnLive( ViewPass pass, RenderObject obj ) => obj.AnimatesVertices || (pass.LightSphere is not null && !obj.IsStatic && obj is CustomObject);

	/// <summary>
	/// Filter by the cache's movement cutoff. The live pass counts newly settled casters for the next cache update.
	/// </summary>
	static bool TakesSettled( ViewPass pass, StaticFilter filter, bool isStatic, ulong moved )
	{
		if ( isStatic ) return filter == StaticFilter.Settled;
		var cached = Borealis.Shadows.SettledCasters.SettledBy( moved, pass.SettledStamp, pass.RestlessStamp );
		if ( filter != StaticFilter.Unsettled ) return cached;
		if ( cached ) return false;

		if ( pass.NewlySettled is { } count && Borealis.Shadows.SettledCasters.Settled( moved ) ) count.Value++;
		return true;
	}

	sealed class CullFeatures
	{
		public int FeatureCount = -1;
		public int TypeCount;
		public int[] ByType = [];
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<RenderWorld, CullFeatures> cullFeatures = new();

	/// <summary>Resolve world type indices against this renderer's feature order before giving the map to cull jobs.</summary>
	internal int[] PrepareCullFeatures( RenderWorld world )
	{
		var map = cullFeatures.GetValue( world, static _ => new CullFeatures() );
		var types = world.ObjectTypes;
		if ( map.FeatureCount != features.Count )
		{
			map.FeatureCount = features.Count;
			map.TypeCount = 0;
		}

		if ( map.ByType.Length < types.Length ) Array.Resize( ref map.ByType, Math.Max( types.Length, map.ByType.Length * 2 ) );
		for ( int t = map.TypeCount; t < types.Length; t++ )
		{
			var feature = 0;
			while ( feature < features.Count && !features[feature].Accepts( types[t] ) ) feature++;
			map.ByType[t] = feature < features.Count ? feature : -1;
		}
		map.TypeCount = types.Length;
		return map.ByType;
	}
}
