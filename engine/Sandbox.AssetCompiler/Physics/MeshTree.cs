using System.Runtime.InteropServices;
using Node = Sandbox.AssetCompiler.Physics.CollisionMesh.Node;
using Float3 = System.Numerics.Vector3;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>
/// Builds the tree of boxes over a mesh's triangles, splitting where the two halves are the least likely to be hit
/// (Wald, "On fast Construction of SAH-based Bounding Volume Hierarchies").
/// </summary>
static class MeshTree
{
	/// <summary>A triangle's box.</summary>
	public readonly record struct Item( Float3 Min, Float3 Max, int Triangle )
	{
		public Float3 Center => 0.5f * (Min + Max);
	}

	struct Box()
	{
		public Float3 Min = new( float.MaxValue );
		public Float3 Max = new( -float.MaxValue );
		public int Count;

		public void Add( Float3 min, Float3 max, int count )
		{
			Min = Float3.Min( Min, min );
			Max = Float3.Max( Max, max );
			Count += count;
		}

		public readonly float Cost
		{
			get
			{
				var size = Max - Min;
				return Count * (2 * (size.X * size.Y + size.Y * size.Z + size.Z * size.X));
			}
		}
	}

	/// <summary>Never split further.</summary>
	const int SmallLeaf = 4;

	/// <summary>Split in half when there's no good place to.</summary>
	const int BigLeaf = 8;

	const int Bins = 8;

	/// <summary>Centres have to be spread out over this much to be split by.</summary>
	const float SmallestSpread = 0.2f;

	/// <summary>Deeper than this it's split in half, since the engine can't use a tree that's 255 deep.</summary>
	const int Deep = 200;

	/// <summary>Parts with more are worth another thread.</summary>
	const int ManyItems = 20000;

	/// <summary>Puts the items in the order of the leaves.</summary>
	public static Node[] Build( Item[] items )
	{
		var nodes = new List<Node>( items.Length );
		Add( nodes, items, 0, items.Length, 0 );
		return [.. nodes];
	}

	static void Add( List<Node> nodes, Item[] all, int start, int count, int depth )
	{
		var items = all.AsSpan( start, count );
		var bounds = new Box();
		foreach ( ref readonly var item in items ) bounds.Add( item.Min, item.Max, 1 );

		var (axis, left) = count <= SmallLeaf ? (-1, 0) : depth < Deep ? Split( items ) : default;
		if ( left == 0 && (count > BigLeaf || (depth >= Deep && count > SmallLeaf)) )
		{
			var size = bounds.Max - bounds.Min;
			(axis, left) = (size.X < size.Y ? size.Y < size.Z ? 2 : 1 : size.X < size.Z ? 2 : 0, count / 2);
		}
		if ( left == 0 )
		{
			nodes.Add( new( bounds.Min, Node.Leaf << 30 | (uint)count, bounds.Max, (uint)start ) );
			return;
		}

		var index = nodes.Count;
		nodes.Add( default );
		var second = count > ManyItems ? AddTogether( nodes, all, start, left, count, depth + 1 ) : null;
		if ( second is null ) Add( nodes, all, start, left, depth + 1 );
		nodes[index] = new( bounds.Min, (uint)axis << 30 | (uint)(nodes.Count - index), bounds.Max, 0 );
		if ( second is null ) Add( nodes, all, start + left, count - left, depth + 1 );
		else nodes.AddRange( second );
	}

	/// <summary>Adds the first part, and returns the second.</summary>
	static List<Node> AddTogether( List<Node> nodes, Item[] all, int start, int left, int count, int depth )
	{
		var second = new List<Node>( (count - left) / 2 );
		Parallel.Invoke( () => Add( nodes, all, start, left, depth ), () => Add( second, all, start + left, count - left, depth ) );
		return second;
	}

	/// <summary>Puts the items on the near side of the best place to split first. None when there's nowhere to.</summary>
	static (int Axis, int Left) Split( Span<Item> items )
	{
		var centers = new Box();
		foreach ( ref readonly var item in items ) centers.Add( item.Center, item.Center, 1 );
		var spread = centers.Max - centers.Min;

		Span<Box> bins = stackalloc Box[3 * Bins];
		bins.Fill( new() );
		var scale = Float3.Zero;
		for ( var axis = 0; axis < 3; axis++ )
		{
			if ( IsSpread( axis ) ) scale[axis] = Bins * (1 - 1.1920929e-7f) / spread[axis];
		}
		foreach ( ref readonly var item in items )
		{
			var bin = scale * (item.Center - centers.Min);
			bins[(int)bin.X].Add( item.Min, item.Max, 1 );
			bins[Bins + (int)bin.Y].Add( item.Min, item.Max, 1 );
			bins[2 * Bins + (int)bin.Z].Add( item.Min, item.Max, 1 );
		}

		var best = (Cost: float.MaxValue, Axis: -1, Bin: 0);
		Span<float> costs = stackalloc float[Bins];
		for ( var axis = 0; axis < 3; axis++ )
		{
			if ( !IsSpread( axis ) ) continue;
			var right = new Box();
			for ( var i = Bins - 1; i > 0; i-- )
			{
				ref var bin = ref bins[axis * Bins + i];
				right.Add( bin.Min, bin.Max, bin.Count );
				costs[i - 1] = right.Count > 0 ? right.Cost : float.PositiveInfinity;
			}
			var left = new Box();
			for ( var i = 0; i < Bins - 1; i++ )
			{
				ref var bin = ref bins[axis * Bins + i];
				left.Add( bin.Min, bin.Max, bin.Count );
				var cost = left.Count > 0 ? left.Cost + costs[i] : float.PositiveInfinity;
				if ( cost < best.Cost ) best = (cost, axis, i);
			}
		}
		if ( best.Axis < 0 ) return default;

		var count = 0;
		for ( var i = 0; i < items.Length; i++ )
		{
			if ( (int)(scale[best.Axis] * (items[i].Center[best.Axis] - centers.Min[best.Axis])) > best.Bin ) continue;
			(items[i], items[count]) = (items[count], items[i]);
			count++;
		}
		return (best.Axis, count);

		bool IsSpread( int axis ) => 0.5f * spread[axis] >= SmallestSpread;
	}
}
