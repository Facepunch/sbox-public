using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Culling;

/// <summary>
/// Moves taken in batches (<see cref="MoveLater"/>). Re-inserting every leaf that leaves its padding costs a walk down and a
/// rebalance up the tree each: about half a microsecond, every frame, for each of tens of thousands of physics props or
/// players, and the tree grows worse with every one. A batch of many instead puts each leaf's new bounds in place and
/// refits the paths above them once (<see cref="RefitFrom"/>), and builds the tree again (binned SAH) when that has left it
/// much worse than it was built.
/// </summary>
internal sealed partial class SpatialTree
{
	/// <summary>A leaf's bounds as last given to <see cref="MoveLater"/>.</summary>
	record struct Pending( int Leaf, Vector3 Min, Vector3 Max );

	Pending[] pending = new Pending[64];
	int pendingCount;

	/// <summary>By node: its entry in <see cref="pending"/> plus 1, or 0 for none.</summary>
	int[] pendingSlots = new int[64];

	readonly Lock settleLock = new();

	/// <summary>Moves held for <see cref="Settle"/>.</summary>
	internal int PendingMoves => Volatile.Read( ref pendingCount );

	/// <summary>The SAH cost (<see cref="Cost"/>) the tree had when last built, or 0 before it was first built.</summary>
	float builtCost;

	/// <summary>Leaves out of their padding a batch must have to be refitted in place rather than re-inserted one by one.</summary>
	internal static int MinBatch { get; set; } = 256;

	/// <summary>How much worse than when it was built (<see cref="Cost"/>) refitting may leave the tree before it's built again.</summary>
	internal static float RebuildFactor { get; set; } = 1.5f;

	/// <summary>Times the tree has been built whole (<see cref="Rebuild"/>), for tests and benchmarks.</summary>
	internal int Rebuilds { get; private set; }

	/// <summary>Batches refitted in place, for tests and benchmarks.</summary>
	internal int Refits { get; private set; }

	/// <summary>
	/// <see cref="Move"/>, but held until the tree is next read or <see cref="Settle"/>d: a leaf moved again meanwhile is moved
	/// once, to where it ended up.
	/// </summary>
	public void MoveLater( int leaf, in Vector3 min, in Vector3 max )
	{
		if ( pendingSlots.Length < nodes.Length ) Array.Resize( ref pendingSlots, nodes.Length );
		var slot = pendingSlots[leaf];
		if ( slot != 0 )
		{
			pending[slot - 1] = new Pending( leaf, min, max );
			return;
		}

		// Most moves stay inside the leaf's padding, and need nothing
		if ( !Escapes( leaf, min, max ) ) return;

		if ( pendingCount == pending.Length ) Array.Resize( ref pending, pending.Length * 2 );
		pending[pendingCount] = new Pending( leaf, min, max );
		pendingSlots[leaf] = ++pendingCount;
	}

	/// <summary>A leaf's held move is dropped: it's removed, or moved now.</summary>
	void Forget( int leaf )
	{
		if ( (uint)leaf >= (uint)pendingSlots.Length ) return;
		var slot = pendingSlots[leaf];
		if ( slot == 0 ) return;
		pending[slot - 1].Leaf = Null;
		pendingSlots[leaf] = 0;
	}

	/// <summary>
	/// Apply the moves <see cref="MoveLater"/> held. Every read of the tree does first; the frame does it before its views
	/// query the tree side by side, so they don't wait on the first to.
	/// </summary>
	public void Settle()
	{
		if ( Volatile.Read( ref pendingCount ) == 0 ) return;
		lock ( settleLock )
		{
			if ( pendingCount == 0 ) return;
			ApplyPending( false );
		}
	}

	/// <summary>
	/// <see cref="Settle"/> with many moves (<see cref="MinParallelMoves"/>) checked, and many branches refitted, side by side on
	/// the job threads: for the frame's settle, from a thread that isn't one of them. The tree comes out as <see cref="Settle"/>
	/// leaves it.
	/// </summary>
	public void SettleSideBySide()
	{
		if ( Volatile.Read( ref pendingCount ) == 0 ) return;
		lock ( settleLock )
		{
			if ( pendingCount == 0 ) return;
			ApplyPending( JobDispatcher.MaxDegreeOfParallelism > 1 );
		}
	}

	/// <summary>Moves at least that <see cref="SettleSideBySide"/> checks on the job threads; as many branches, it refits there.</summary>
	internal static int MinParallelMoves { get; set; } = 8192;

	/// <summary>Whether <see cref="SettleSideBySide"/> would work side by side: moves pending past <see cref="MinParallelMoves"/>.</summary>
	public bool SettlesSideBySide => Volatile.Read( ref pendingCount ) >= MinParallelMoves;

	// By pending move, whether CheckEscapes found it out of its padding (its fat bounds then already placed)
	byte[] escapes = [];

	void ApplyPending( bool parallel )
	{
		// Those out of their padding, as Move would re-insert
		var moves = pending.AsSpan( 0, pendingCount );
		var escaped = 0;
		parallel &= moves.Length >= MinParallelMoves;
		if ( parallel )
		{
			// Each move touches only its own leaf: checked, and the leaf padded again, side by side; kept in order after
			if ( escapes.Length < moves.Length ) escapes = new byte[Math.Max( moves.Length, escapes.Length * 2 )];
			JobDispatcher.ForBatched( moves.Length, this, static ( tree, start, end ) => tree.CheckEscapes( start, end ) );
			for ( int i = 0; i < moves.Length; i++ )
			{
				if ( escapes[i] != 0 ) moves[escaped++] = moves[i];
			}
		}
		else
		{
			for ( int i = 0; i < moves.Length; i++ )
			{
				var move = moves[i];
				if ( move.Leaf == Null ) continue;
				pendingSlots[move.Leaf] = 0;
				if ( !Escapes( move.Leaf, move.Min, move.Max ) ) continue;
				moves[escaped++] = move;
			}
		}

		if ( escaped < MinBatch )
		{
			// Re-inserted at their bounds, whether or not they were padded already
			for ( int i = 0; i < escaped; i++ )
			{
				var move = moves[i];
				Reinsert( move.Leaf, move.Min, move.Max );
			}
		}
		else
		{
			if ( !parallel )
			{
				for ( int i = 0; i < escaped; i++ ) Pad( moves[i] );
			}

			Refits++;
			var cost = RefitFrom( moves[..escaped], parallel );
			if ( builtCost <= 0 || cost > builtCost * RebuildFactor ) Rebuild();
		}

		Volatile.Write( ref pendingCount, 0 );
	}

	/// <summary>A moved leaf's bounds, padded: as a batch places them before refitting.</summary>
	void Pad( in Pending move )
	{
		ref var node = ref nodes[move.Leaf];
		var margin = Margin( move.Min, move.Max );
		node.Min = move.Min - margin;
		node.Max = move.Max + margin;
	}

	/// <summary>The pending moves from <paramref name="start"/> to <paramref name="end"/>: which escape, each padded at its bounds if so.</summary>
	void CheckEscapes( int start, int end )
	{
		for ( int i = start; i < end; i++ )
		{
			ref readonly var move = ref pending[i];
			escapes[i] = 0;
			if ( move.Leaf == Null ) continue;
			pendingSlots[move.Leaf] = 0;
			if ( !Escapes( move.Leaf, move.Min, move.Max ) ) continue;
			escapes[i] = 1;
			Pad( move );
		}
	}

	/// <summary>Whether bounds leave the leaf's padding, or have shrunk well inside it (<see cref="Move"/>).</summary>
	bool Escapes( int leaf, in Vector3 min, in Vector3 max )
	{
		ref var node = ref nodes[leaf];
		var margin = Margin( min, max );
		var fatMin = min - margin;
		var fatMax = max + margin;
		return !Contains( node.Min, node.Max, min, max ) || !Contains( fatMin - 4.0f * margin, fatMax + 4.0f * margin, node.Min, node.Max );
	}

	/// <summary>
	/// Every branch's bounds from its children's again, children before parents; returns the tree's SAH cost (<see cref="Cost"/>).
	/// </summary>
	float RefitAll( bool parallel = false )
	{
		var order = Branches();
		if ( parallel && order.Length >= MinParallelMoves ) return RefitSideBySide( order );
		var area = 0.0;
		for ( int i = order.Length - 1; i >= 0; i-- )
		{
			ref var node = ref nodes[order[i]];
			ref readonly var child1 = ref nodes[node.Child1];
			ref readonly var child2 = ref nodes[node.Child2];
			node.Min = Vector3.Min( child1.Min, child2.Min );
			node.Max = Vector3.Max( child1.Max, child2.Max );
			area += Area( node.Min, node.Max );
		}

		(areaSum, areaVersion, partialRefits) = (area, version, 0);
		return Relative( (float)area );
	}

	/// <summary>The branches' areas summed as <see cref="RefitAll"/> last found them and partial refits kept them since.</summary>
	double areaSum;

	/// <summary>The tree's cost from <see cref="areaSum"/>, for the tests: <see cref="Cost"/> without going over it again.</summary>
	internal float RunningCost => Relative( (float)areaSum );

	/// <summary>The tree's shape (<see cref="version"/>) <see cref="areaSum"/> holds for, or -1.</summary>
	int areaVersion = -1;
	int partialRefits;

	/// <summary>Partial refits before the next is a whole one, so the running area doesn't drift.</summary>
	const int PartialRefitRun = 64;

	/// <summary>
	/// Refit only the paths from <paramref name="moves"/>' leaves up, each as far as a branch its children leave unchanged, and
	/// keep the summed area as it goes; returns the tree's SAH cost. A tree of tens of thousands of still props then costs only
	/// the moving ones' paths, where a whole refit went over every branch. The whole refit still when the tree changed shape
	/// since the last (the sum isn't known) or when the moves would cover most of it anyway.
	/// </summary>
	float RefitFrom( ReadOnlySpan<Pending> moves, bool parallel = false )
	{
		if ( root == Null ) return 0;
		var branches = nodes[root].LeafCount - 1;
		if ( areaVersion != version || partialRefits >= PartialRefitRun || moves.Length * 4 > branches ) return RefitAll( parallel );

		partialRefits++;
		var area = areaSum;
		foreach ( ref readonly var move in moves )
		{
			for ( var index = nodes[move.Leaf].Parent; index != Null; index = nodes[index].Parent )
			{
				ref var node = ref nodes[index];
				ref readonly var child1 = ref nodes[node.Child1];
				ref readonly var child2 = ref nodes[node.Child2];
				var min = Vector3.Min( child1.Min, child2.Min );
				var max = Vector3.Max( child1.Max, child2.Max );

				// Unchanged: what's above already holds it (it was fitted after this branch last changed)
				if ( min == node.Min && max == node.Max ) break;
				area += Area( min, max ) - Area( node.Min, node.Max );
				node.Min = min;
				node.Max = max;
			}
		}

		areaSum = area;
		return Relative( (float)area );
	}

	/// <summary>Subtrees <see cref="RefitSideBySide"/> refits apart, about.</summary>
	const int RefitTasks = 64;

	// RefitSideBySide's subtrees, the branches above them (in breadth-first order), and each subtree's summed area
	readonly List<int> refitRoots = new(), refitTop = new();
	double[] refitAreas = [];

	/// <summary>
	/// <see cref="RefitAll"/> with the tree split into subtrees (whole ones, a range each of <paramref name="order"/>, which lists
	/// every subtree's branches together) refitted side by side, then the branches above them here. The area is summed in a
	/// fixed order, so the same tree sums the same.
	/// </summary>
	float RefitSideBySide( ReadOnlySpan<int> order )
	{
		// Down from the root a level at a time, until there are enough subtrees
		refitRoots.Clear();
		refitTop.Clear();
		refitRoots.Add( root );
		while ( refitRoots.Count < RefitTasks )
		{
			var level = refitRoots.Count;
			var split = false;
			for ( int i = 0; i < level; i++ )
			{
				var index = refitRoots[i];
				ref readonly var node = ref nodes[index];
				if ( node.IsLeaf )
				{
					refitRoots.Add( index );
					continue;
				}

				refitTop.Add( index );
				refitRoots.Add( node.Child1 );
				refitRoots.Add( node.Child2 );
				split = true;
			}

			refitRoots.RemoveRange( 0, level );
			if ( !split ) break;
		}

		if ( refitAreas.Length < refitRoots.Count ) refitAreas = new double[Math.Max( refitRoots.Count, RefitTasks * 2 )];
		JobDispatcher.ForBatched( refitRoots.Count, this, static ( tree, start, end ) =>
		{
			for ( int i = start; i < end; i++ ) tree.refitAreas[i] = tree.RefitSubtree( tree.refitRoots[i] );
		}, itemsPerBatch: 1 );

		var area = 0.0;
		for ( int i = 0; i < refitRoots.Count; i++ ) area += refitAreas[i];
		for ( int i = refitTop.Count - 1; i >= 0; i-- )
		{
			ref var node = ref nodes[refitTop[i]];
			ref readonly var child1 = ref nodes[node.Child1];
			ref readonly var child2 = ref nodes[node.Child2];
			node.Min = Vector3.Min( child1.Min, child2.Min );
			node.Max = Vector3.Max( child1.Max, child2.Max );
			area += Area( node.Min, node.Max );
		}

		(areaSum, areaVersion, partialRefits) = (area, version, 0);
		return Relative( (float)area );
	}

	/// <summary>A subtree's branches refitted, children before parents, from its range of <see cref="Branches"/>; their summed area.</summary>
	double RefitSubtree( int subtree )
	{
		ref readonly var top = ref nodes[subtree];
		if ( top.IsLeaf ) return 0;
		var first = branchAt[subtree];
		var area = 0.0;
		for ( int i = first + top.LeafCount - 2; i >= first; i-- )
		{
			ref var node = ref nodes[branchScratch[i]];
			ref readonly var child1 = ref nodes[node.Child1];
			ref readonly var child2 = ref nodes[node.Child2];
			node.Min = Vector3.Min( child1.Min, child2.Min );
			node.Max = Vector3.Max( child1.Max, child2.Max );
			area += Area( node.Min, node.Max );
		}

		return area;
	}

	int[] branchScratch = [];
	int[] stackScratch = [];

	/// <summary>By node, a branch's place in <see cref="Branches"/>: its subtree's branches follow it, its own first.</summary>
	int[] branchAt = [];
	int branchCount, branchVersion = -1;

	/// <summary>The branches, each before its children: kept while the tree keeps its shape (<see cref="version"/>).</summary>
	ReadOnlySpan<int> Branches()
	{
		if ( root == Null || nodes[root].IsLeaf ) return default;
		if ( branchVersion == version ) return branchScratch.AsSpan( 0, branchCount );
		var leaves = nodes[root].LeafCount;
		if ( branchScratch.Length < leaves ) branchScratch = new int[Math.Max( leaves, branchScratch.Length * 2 )];
		if ( stackScratch.Length < nodes[root].Height + 2 ) stackScratch = new int[Math.Max( nodes[root].Height + 2, 64 )];

		if ( branchAt.Length < nodes.Length ) branchAt = new int[nodes.Length];
		var count = 0;
		var stack = stackScratch;
		var top = 0;
		stack[top++] = root;
		while ( top > 0 )
		{
			var index = stack[--top];
			ref readonly var node = ref nodes[index];
			if ( node.IsLeaf ) continue;
			branchAt[index] = count;
			branchScratch[count++] = index;
			stack[top++] = node.Child1;
			stack[top++] = node.Child2;
		}

		(branchCount, branchVersion) = (count, version);
		return branchScratch.AsSpan( 0, count );
	}

	/// <summary>
	/// The tree's SAH cost: its branches' surface areas summed, over its root's. What a ray or box through the root expects to
	/// test; a refit tree whose leaves moved apart from those they were built beside costs more.
	/// </summary>
	internal float Cost()
	{
		Settle();
		var area = 0.0f;
		foreach ( var index in Branches() ) area += Area( nodes[index].Min, nodes[index].Max );
		return Relative( area );
	}

	float Relative( float area )
	{
		if ( root == Null ) return 0;
		var rootArea = Area( nodes[root].Min, nodes[root].Max );
		return rootArea > 0 ? area / rootArea : 0;
	}

	/// <summary>A leaf as the build sorts it: its handle, bounds and centre side by side, so the build reads no nodes.</summary>
	record struct BuildLeaf( int Leaf, Vector3 Min, Vector3 Max, Vector3 Centroid );

	BuildLeaf[] buildScratch = [];
	float[] keyScratch = [];

	/// <summary>
	/// Build the branches again over the same leaves, top down by binned SAH. Leaves keep their handles; everything that
	/// remembered the tree's shape is told by <see cref="Version"/>.
	/// </summary>
	void Rebuild()
	{
		Rebuilds++;
		if ( root == Null || nodes[root].IsLeaf )
		{
			builtCost = 0;
			return;
		}

		var count = nodes[root].LeafCount;
		if ( buildScratch.Length < count ) buildScratch = new BuildLeaf[Math.Max( count, buildScratch.Length * 2 )];
		if ( keyScratch.Length < count ) keyScratch = new float[buildScratch.Length];

		// The leaves, and every branch freed for the build to take again (as many as it needs)
		var leaves = 0;
		var stack = new Stack<int>();
		stack.Push( root );
		while ( stack.TryPop( out var index ) )
		{
			ref readonly var node = ref nodes[index];
			if ( node.IsLeaf )
			{
				buildScratch[leaves++] = new BuildLeaf( index, node.Min, node.Max, (node.Min + node.Max) * 0.5f );
				continue;
			}

			stack.Push( node.Child1 );
			stack.Push( node.Child2 );
			FreeNode( index );
		}

		version++;
		root = Build( 0, leaves );
		nodes[root].Parent = Null;
		builtCost = RefitAll();
	}

	const int Bins = 16;

	/// <summary>A subtree over <see cref="buildScratch"/>[start, start + count), its root returned for the caller to adopt.</summary>
	int Build( int start, int count )
	{
		if ( count == 1 ) return buildScratch[start].Leaf;

		var leaves = buildScratch.AsSpan( start, count );
		var centroidMin = new Vector3( float.MaxValue );
		var centroidMax = new Vector3( float.MinValue );
		foreach ( ref readonly var leaf in leaves )
		{
			centroidMin = Vector3.Min( centroidMin, leaf.Centroid );
			centroidMax = Vector3.Max( centroidMax, leaf.Centroid );
		}

		var extent = centroidMax - centroidMin;
		var axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
		var split = count / 2;
		if ( extent[axis] > 0 )
		{
			split = SahSplit( leaves, axis, centroidMin[axis], extent[axis] );

			// A lopsided split keeps the tree's depth (and the queries' stack and the marks' recursion) in check: half and half
			if ( split <= 0 || split >= count || (count > 64 && Math.Min( split, count - split ) < count / 16) )
			{
				var keys = keyScratch.AsSpan( start, count );
				for ( int i = 0; i < count; i++ ) keys[i] = leaves[i].Centroid[axis];
				keys.Sort( leaves );
				split = count / 2;
			}
		}

		var left = Build( start, split );
		var right = Build( start + split, count - split );

		var branch = AllocateNode();
		ref var node = ref nodes[branch];
		ref var child1 = ref nodes[left];
		ref var child2 = ref nodes[right];
		node.Child1 = left;
		node.Child2 = right;
		node.Height = 1 + Math.Max( child1.Height, child2.Height );
		node.LeafCount = child1.LeafCount + child2.LeafCount;
		node.Min = Vector3.Min( child1.Min, child2.Min );
		node.Max = Vector3.Max( child1.Max, child2.Max );
		child1.Parent = branch;
		child2.Parent = branch;
		return branch;
	}

	/// <summary>
	/// Partition <paramref name="leaves"/> at the bin boundary along <paramref name="axis"/> with the least SAH cost; returns
	/// how many went left.
	/// </summary>
	static int SahSplit( Span<BuildLeaf> leaves, int axis, float min, float extent )
	{
		Span<int> counts = stackalloc int[Bins];
		Span<Vector3> binMin = stackalloc Vector3[Bins];
		Span<Vector3> binMax = stackalloc Vector3[Bins];
		binMin.Fill( new Vector3( float.MaxValue ) );
		binMax.Fill( new Vector3( float.MinValue ) );
		counts.Clear();

		var scale = Bins / extent;
		foreach ( ref readonly var leaf in leaves )
		{
			var bin = Math.Clamp( (int)((leaf.Centroid[axis] - min) * scale), 0, Bins - 1 );
			counts[bin]++;
			binMin[bin] = Vector3.Min( binMin[bin], leaf.Min );
			binMax[bin] = Vector3.Max( binMax[bin], leaf.Max );
		}

		// The cost of leaving bins [0, b] on the left: right sides swept first
		Span<float> rightCost = stackalloc float[Bins];
		var rMin = new Vector3( float.MaxValue );
		var rMax = new Vector3( float.MinValue );
		var rCount = 0;
		for ( int b = Bins - 1; b > 0; b-- )
		{
			if ( counts[b] > 0 )
			{
				rMin = Vector3.Min( rMin, binMin[b] );
				rMax = Vector3.Max( rMax, binMax[b] );
				rCount += counts[b];
			}

			rightCost[b] = rCount == 0 ? 0 : Area( rMin, rMax ) * rCount;
		}

		var best = -1;
		var bestCost = float.MaxValue;
		var lMin = new Vector3( float.MaxValue );
		var lMax = new Vector3( float.MinValue );
		var lCount = 0;
		for ( int b = 0; b < Bins - 1; b++ )
		{
			if ( counts[b] > 0 )
			{
				lMin = Vector3.Min( lMin, binMin[b] );
				lMax = Vector3.Max( lMax, binMax[b] );
				lCount += counts[b];
			}

			if ( lCount == 0 || lCount == leaves.Length ) continue;
			var cost = Area( lMin, lMax ) * lCount + rightCost[b + 1];
			if ( cost < bestCost )
			{
				bestCost = cost;
				best = b;
			}
		}

		if ( best < 0 ) return 0;

		// In place: the bins up to the best to the front
		var front = 0;
		for ( int i = 0; i < leaves.Length; i++ )
		{
			var bin = Math.Clamp( (int)((leaves[i].Centroid[axis] - min) * scale), 0, Bins - 1 );
			if ( bin > best ) continue;
			(leaves[front], leaves[i]) = (leaves[i], leaves[front]);
			front++;
		}

		return front;
	}
}
