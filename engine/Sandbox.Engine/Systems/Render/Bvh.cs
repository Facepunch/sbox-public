using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox.Rendering;

/// <summary>
/// A bounding volume hierarchy over triangles, traced in any shader by including <c>sbox/classes/bvh.slangh</c>
/// and calling <see cref="Bind"/>. It needs no hardware ray tracing.
/// </summary>
public sealed class Bvh : IDisposable
{
	/// <summary>
	/// An inner node, holding both its children's boxes so one read tests both. A child is the index of an inner node,
	/// or <c>~(first triangle &lt;&lt; 3 | count)</c> for a leaf. The root is the first.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	struct Node
	{
		public Vector3 LeftMins;
		public int Left;
		public Vector3 LeftMaxs;
		public int Right;
		public Vector3 RightMins;
		public int Unused0;
		public Vector3 RightMaxs;
		public int Unused1;
	}

	[StructLayout( LayoutKind.Sequential )]
	struct Triangle
	{
		public Vector3 A;

		/// <summary>
		/// Its place in the list it was built from, which a hit returns.
		/// </summary>
		public uint Id;

		public Vector3 AB;
		public uint Unused0;
		public Vector3 AC;
		public uint Unused1;
	}

	const int LeafSize = 4;

	/// <summary>
	/// The deepest a leaf can be. The traversal stack in <c>sbox/classes/bvh.slangh</c> (<c>BVH_STACK</c>) holds one
	/// node a level.
	/// </summary>
	internal const int MaxDepth = 48;

	readonly Node[] nodes;
	readonly Triangle[] triangles;

	GpuBuffer<Node> nodeBuffer;
	GpuBuffer<Triangle> triangleBuffer;

	/// <summary>
	/// Build from a triangle list, three vertices each.
	/// </summary>
	public Bvh( ReadOnlySpan<Vector3> vertices )
	{
		if ( vertices.Length % 3 != 0 )
			throw new ArgumentException( "Expected three vertices per triangle", nameof( vertices ) );

		// Nothing to hit: a root whose children are empty leaves
		if ( vertices.IsEmpty )
		{
			nodes = [new Node { Left = ~0, Right = ~0 }];
			triangles = [];
			return;
		}

		var source = new Triangle[vertices.Length / 3];
		for ( var i = 0; i < source.Length; i++ )
		{
			Vector3 a = vertices[i * 3], b = vertices[i * 3 + 1], c = vertices[i * 3 + 2];
			source[i] = new Triangle { A = a, AB = b - a, AC = c - a, Id = (uint)i };
		}

		var (boxes, references) = Pieces( source );
		var centroids = new Vector3[boxes.Length];
		var order = new int[boxes.Length];
		Parallel.ForEach( Partitioner.Create( 0, boxes.Length ), range =>
		{
			for ( var i = range.Item1; i < range.Item2; i++ )
			{
				centroids[i] = (boxes[i].Mins + boxes[i].Maxs) * 0.5f;
				order[i] = i;
			}
		} );

		var pool = new Pool( boxes.Length );
		var root = Build( pool, boxes, centroids, order, 0, boxes.Length, 0 );

		// Laid out depth first, the root first, so a walk down the tree reads nodes near each other. A tree of one leaf
		// still starts at an inner node, its other child an empty leaf
		if ( root.Child < 0 )
		{
			nodes = [new Node { LeftMins = root.Mins, LeftMaxs = root.Maxs, Left = root.Child, RightMins = root.Mins, RightMaxs = root.Maxs, Right = ~0 }];
		}
		else
		{
			var laid = new Node[pool.Count];
			var next = 0;
			Place( root.Child );
			nodes = laid;

			int Place( int index )
			{
				var at = next++;
				var node = pool.Nodes[index];
				if ( node.Left >= 0 ) node.Left = Place( node.Left );
				if ( node.Right >= 0 ) node.Right = Place( node.Right );
				laid[at] = node;
				return at;
			}
		}

		triangles = new Triangle[order.Length];
		Parallel.ForEach( Partitioner.Create( 0, order.Length ), range =>
		{
			for ( var i = range.Item1; i < range.Item2; i++ ) triangles[i] = source[references[order[i]]];
		} );
	}

	/// <summary>
	/// What the leaves reference: each triangle once, with its box, except those far bigger than the scene's detail. Their
	/// boxes would make every node above them as big, and rays step into all of those, so they're cut into pieces along
	/// their boxes, each piece's box clipped to the triangle. A ray then only meets the pieces near it, and hits the same
	/// triangle through any of them. Biggest first, up to a quarter more references.
	/// </summary>
	static ((Vector3 Mins, Vector3 Maxs)[] Boxes, int[] Triangles) Pieces( Triangle[] source )
	{
		var boxes = new (Vector3 Mins, Vector3 Maxs)[source.Length];
		var sceneMins = new Vector3( float.MaxValue );
		var sceneMaxs = new Vector3( float.MinValue );
		var gate = new object();

		Parallel.ForEach( Partitioner.Create( 0, source.Length ), range =>
		{
			var (lo, hi) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
			for ( var i = range.Item1; i < range.Item2; i++ )
			{
				boxes[i] = Bounds( source[i] );
				lo = Vector3.Min( lo, boxes[i].Mins );
				hi = Vector3.Max( hi, boxes[i].Maxs );
			}

			lock ( gate ) (sceneMins, sceneMaxs) = (Vector3.Min( sceneMins, lo ), Vector3.Max( sceneMaxs, hi ));
		} );

		var references = new List<int>( source.Length + source.Length / 4 );
		references.AddRange( Enumerable.Range( 0, source.Length ) );
		var scene = sceneMaxs - sceneMins;
		var detail = MathF.Max( MathF.Max( scene.x, scene.y ), scene.z ) / 512;
		if ( !(detail > 0) ) return (boxes, references.ToArray());

		var big = Enumerable.Range( 0, source.Length ).Where( i => Longest( boxes[i] ) > detail ).ToArray();
		var keys = big.Select( i => -Longest( boxes[i] ) ).ToArray();
		Array.Sort( keys, big );

		// Cut a batch at a time on every core, kept biggest first until one doesn't fit the room left, so the result is the
		// same however the cores share it and little is cut that isn't kept
		var room = source.Length / 4;
		var added = new List<(Vector3 Mins, Vector3 Maxs)>();
		const int Batch = 1024;

		for ( var start = 0; start < big.Length && room > 0; start += Batch )
		{
			var batch = big.AsSpan( start, Math.Min( Batch, big.Length - start ) ).ToArray();
			var cut = new List<(Vector3 Mins, Vector3 Maxs)>[batch.Length];
			Parallel.For( 0, batch.Length, b => cut[b] = Cut( source[batch[b]], boxes[batch[b]], detail ) );

			for ( var b = 0; b < batch.Length && room > 0; b++ )
			{
				var pieces = cut[b];
				if ( pieces.Count < 2 ) continue;
				if ( pieces.Count - 1 > room )
				{
					room = 0;
					break;
				}

				// The first piece takes the whole triangle's place
				boxes[batch[b]] = pieces[0];
				for ( var p = 1; p < pieces.Count; p++ )
				{
					added.Add( pieces[p] );
					references.Add( batch[b] );
				}

				room -= pieces.Count - 1;
			}
		}

		return ([.. boxes, .. added], references.ToArray());
	}

	/// <summary>
	/// A triangle's pieces: its box halved along its longest side until each is no bigger than the scene's detail, or it's
	/// in 256 pieces, each clipped to the triangle.
	/// </summary>
	static List<(Vector3 Mins, Vector3 Maxs)> Cut( Triangle triangle, (Vector3 Mins, Vector3 Maxs) box, float detail )
	{
		var pieces = new List<(Vector3 Mins, Vector3 Maxs)>();
		Halve( box.Mins, box.Maxs, 0 );
		return pieces;

		void Halve( Vector3 mins, Vector3 maxs, int depth )
		{
			var size = maxs - mins;
			var axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
			if ( size[axis] <= detail || depth >= 8 )
			{
				pieces.Add( (mins, maxs) );
				return;
			}

			var middle = (mins[axis] + maxs[axis]) * 0.5f;
			if ( Clip( triangle, mins, With( maxs, axis, middle ), out var lo, out var hi ) ) Halve( lo, hi, depth + 1 );
			if ( Clip( triangle, With( mins, axis, middle ), maxs, out lo, out hi ) ) Halve( lo, hi, depth + 1 );
		}
	}

	static (Vector3 Mins, Vector3 Maxs) Bounds( in Triangle triangle )
	{
		Vector3 a = triangle.A, b = a + triangle.AB, c = a + triangle.AC;
		return (Vector3.Min( a, Vector3.Min( b, c ) ), Vector3.Max( a, Vector3.Max( b, c ) ));
	}

	static float Longest( (Vector3 Mins, Vector3 Maxs) box )
	{
		var size = box.Maxs - box.Mins;
		return MathF.Max( MathF.Max( size.x, size.y ), size.z );
	}

	static Vector3 With( Vector3 vector, int axis, float value ) => axis == 0 ? vector.WithX( value ) : axis == 1 ? vector.WithY( value ) : vector.WithZ( value );

	/// <summary>
	/// The box around the part of a triangle inside a box, a hair bigger so a ray on the cut still meets a piece. False if
	/// none of it is inside.
	/// </summary>
	static bool Clip( in Triangle triangle, Vector3 mins, Vector3 maxs, out Vector3 lo, out Vector3 hi )
	{
		// Sutherland-Hodgman: a triangle cut by six planes has at most nine corners
		Span<Vector3> polygon = stackalloc Vector3[12];
		Span<Vector3> clipped = stackalloc Vector3[12];
		polygon[0] = triangle.A;
		polygon[1] = triangle.A + triangle.AB;
		polygon[2] = triangle.A + triangle.AC;
		var count = 3;

		for ( var plane = 0; plane < 6 && count > 0; plane++ )
		{
			var axis = plane >> 1;
			var upper = (plane & 1) != 0;
			var bound = upper ? maxs[axis] : mins[axis];
			var kept = 0;

			for ( var i = 0; i < count; i++ )
			{
				Vector3 p = polygon[i], q = polygon[(i + 1) % count];
				var dp = upper ? bound - p[axis] : p[axis] - bound;
				var dq = upper ? bound - q[axis] : q[axis] - bound;

				if ( dp >= 0 ) clipped[kept++] = p;
				if ( (dp >= 0) != (dq >= 0) ) clipped[kept++] = With( p + (q - p) * (dp / (dp - dq)), axis, bound );
			}

			clipped[..kept].CopyTo( polygon );
			count = kept;
		}

		lo = new Vector3( float.MaxValue );
		hi = new Vector3( float.MinValue );
		if ( count == 0 ) return false;

		for ( var i = 0; i < count; i++ )
		{
			lo = Vector3.Min( lo, polygon[i] );
			hi = Vector3.Max( hi, polygon[i] );
		}

		var skin = (hi - lo).Length * 1e-4f + 1e-3f;
		lo = Vector3.Max( lo - skin, mins - skin );
		hi = Vector3.Min( hi + skin, maxs + skin );
		return true;
	}

	/// <summary>
	/// Inner nodes as they're made, on any core, children pointing at each other here. There's at most one fewer than
	/// there are triangles.
	/// </summary>
	sealed class Pool( int triangles )
	{
		public readonly Node[] Nodes = new Node[Math.Max( 1, triangles )];
		public int Count;
	}

	/// <summary>
	/// A subtree: its root's place in the pool, or the leaf it is, and its box.
	/// </summary>
	readonly record struct Subtree( int Child, Vector3 Mins, Vector3 Maxs );

	static Subtree Build( Pool pool, (Vector3 Mins, Vector3 Maxs)[] source, Vector3[] centroids, int[] order, int first, int count, int depth )
	{
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );
		var centroidMins = mins;
		var centroidMaxs = maxs;

		for ( var i = first; i < first + count; i++ )
		{
			var (lo, hi) = source[order[i]];
			mins = Vector3.Min( mins, lo );
			maxs = Vector3.Max( maxs, hi );
			centroidMins = Vector3.Min( centroidMins, centroids[order[i]] );
			centroidMaxs = Vector3.Max( centroidMaxs, centroids[order[i]] );
		}

		if ( count <= LeafSize )
			return new Subtree( ~(first << 3 | count), mins, maxs );

		var extent = centroidMaxs - centroidMins;
		var half = count / 2;

		// Halving from here down reaches MaxDepth exactly, so only split by area while there's depth to spare
		if ( depth + Levels( count ) < MaxDepth - 1 )
		{
			var (axis, plane) = Split( source, centroids, order, first, count, centroidMins, extent );
			if ( plane > 0 )
			{
				// Triangles in bins before the plane go first
				var scale = Bins / extent[axis];
				half = 0;
				for ( var i = first; i < first + count; i++ )
				{
					if ( Bin( centroids[order[i]][axis], centroidMins[axis], scale ) >= plane ) continue;
					(order[i], order[first + half]) = (order[first + half], order[i]);
					half++;
				}
			}
		}
		else
		{
			// Halves along the widest spread of centres
			var axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
			var keys = new float[count];
			for ( var i = 0; i < count; i++ ) keys[i] = centroids[order[first + i]][axis];
			keys.AsSpan().Sort( order.AsSpan( first, count ) );
		}

		// The two sides build at once, until they're too small to be worth a thread
		Subtree left = default, right = default;
		if ( count > 4096 )
			Parallel.Invoke( () => left = Build( pool, source, centroids, order, first, half, depth + 1 ), () => right = Build( pool, source, centroids, order, first + half, count - half, depth + 1 ) );
		else
			(left, right) = (Build( pool, source, centroids, order, first, half, depth + 1 ), Build( pool, source, centroids, order, first + half, count - half, depth + 1 ));

		var index = Interlocked.Increment( ref pool.Count ) - 1;
		pool.Nodes[index] = new Node { LeftMins = left.Mins, LeftMaxs = left.Maxs, Left = left.Child, RightMins = right.Mins, RightMaxs = right.Maxs, Right = right.Child };
		return new Subtree( index, mins, maxs );
	}

	// Levels of inner nodes halving leaves this many triangles needs
	static int Levels( int count )
	{
		var levels = 0;
		for ( var leaves = (count + LeafSize - 1) / LeafSize; leaves > 1; leaves = (leaves + 1) / 2 ) levels++;
		return levels;
	}

	const int Bins = 16;

	static int Bin( float centroid, float mins, float scale ) => Math.Min( Bins - 1, (int)((centroid - mins) * scale) );

	static float Area( Vector3 mins, Vector3 maxs )
	{
		var size = Vector3.Max( maxs - mins, Vector3.Zero );
		return size.x * size.y + size.y * size.z + size.z * size.x;
	}

	/// <summary>
	/// The surface area heuristic over binned centroids: the axis and bin to split before where the two sides' areas times
	/// their triangles add up least. Plane 0 if every centroid is in one place.
	/// </summary>
	static (int Axis, int Plane) Split( (Vector3 Mins, Vector3 Maxs)[] source, Vector3[] centroids, int[] order, int first, int count, Vector3 mins, Vector3 extent )
	{
		var best = (Axis: 0, Plane: 0, Cost: float.MaxValue);
		Span<int> counts = stackalloc int[Bins];
		Span<Vector3> binMins = stackalloc Vector3[Bins];
		Span<Vector3> binMaxs = stackalloc Vector3[Bins];
		Span<float> rightCost = stackalloc float[Bins];

		for ( var axis = 0; axis < 3; axis++ )
		{
			if ( extent[axis] <= 0 ) continue;

			counts.Clear();
			binMins.Fill( new Vector3( float.MaxValue ) );
			binMaxs.Fill( new Vector3( float.MinValue ) );

			for ( var i = first; i < first + count; i++ )
			{
				var b = Bin( centroids[order[i]][axis], mins[axis], Bins / extent[axis] );
				var (lo, hi) = source[order[i]];
				counts[b]++;
				binMins[b] = Vector3.Min( binMins[b], lo );
				binMaxs[b] = Vector3.Max( binMaxs[b], hi );
			}

			var (rMins, rMaxs, rCount) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ), 0);
			for ( var p = Bins - 1; p > 0; p-- )
			{
				(rMins, rMaxs, rCount) = (Vector3.Min( rMins, binMins[p] ), Vector3.Max( rMaxs, binMaxs[p] ), rCount + counts[p]);
				rightCost[p] = Area( rMins, rMaxs ) * rCount;
			}

			var (lMins, lMaxs, lCount) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ), 0);
			for ( var p = 1; p < Bins; p++ )
			{
				(lMins, lMaxs, lCount) = (Vector3.Min( lMins, binMins[p - 1] ), Vector3.Max( lMaxs, binMaxs[p - 1] ), lCount + counts[p - 1]);
				var cost = Area( lMins, lMaxs ) * lCount + rightCost[p];
				if ( lCount > 0 && lCount < count && cost < best.Cost ) best = (axis, p, cost);
			}
		}

		return (best.Axis, best.Plane);
	}

	/// <summary>
	/// Set the buffers <c>sbox/classes/bvh.slangh</c> reads, uploading them on first use.
	/// </summary>
	public void Bind( RenderAttributes attributes )
	{
		if ( nodeBuffer is null )
		{
			nodeBuffer = new GpuBuffer<Node>( nodes.Length, debugName: "BvhNodes" );
			nodeBuffer.SetData( nodes.AsSpan() );

			// A buffer can't be empty
			triangleBuffer = new GpuBuffer<Triangle>( Math.Max( 1, triangles.Length ), debugName: "BvhTriangles" );
			if ( triangles.Length > 0 )
				triangleBuffer.SetData( triangles.AsSpan() );
		}

		attributes.Set( "BvhNodes", nodeBuffer );
		attributes.Set( "BvhTriangles", triangleBuffer );
	}

	public void Dispose()
	{
		nodeBuffer?.Dispose();
		triangleBuffer?.Dispose();
		nodeBuffer = null;
		triangleBuffer = null;
	}
}
