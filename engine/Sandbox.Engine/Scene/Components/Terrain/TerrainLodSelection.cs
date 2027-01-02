using static Sandbox.TerrainClipmap;

namespace Sandbox;

/// <summary>
/// Picks the terrain's quadtree nodes for a camera: a node is split while its error (<see cref="TerrainLodTree"/>) would
/// cover more than <see cref="View.PixelError"/> pixels at its nearest point, the way Unreal and Nanite choose detail by
/// screen-space error. Flat ground stays coarse however close it is, and a cliff gets full detail however far. The leaves are
/// then balanced so neighbours differ by at most one level, and each leaf is told which of its edges face a neighbour with
/// fewer vertices: the vertex shader lays that edge on the neighbour's, so the two meet without a crack.
/// </summary>
internal sealed class TerrainLodSelection
{
	public const int Cells = TerrainHeightBounds.TileTexels;

	/// <summary>
	/// How far from the camera displacement gets a vertex per texel (or subdivided texel). Each doubling of the distance halves
	/// that, which bounds the vertices it can ask for however strong it is.
	/// </summary>
	public const int DisplacementTexels = 128;

	/// <summary>Edge flags in <see cref="Meshlet.Pad"/>: the neighbour across that edge is a level coarser.</summary>
	public const uint EdgeMinX = 1, EdgeMaxX = 2, EdgeMinY = 4, EdgeMaxY = 8;

	/// <summary>
	/// Where <see cref="Meshlet.Pad"/> has the same four flags for a neighbour that isn't subdivided, set for a coarser one and
	/// for one beside a node that is.
	/// </summary>
	public const int PlainShift = 16;

	private const int DensityShift = 12;

	/// <summary>
	/// What the selection is for, in terrain-local space. <see cref="ProjectionScale"/> is the screen's height in pixels over
	/// 2 tan(fov/2), or with <see cref="Orthographic"/> pixels per unit, in world units: <see cref="Scale"/> is the terrain's.
	/// <see cref="Dirty"/> is a texel region edited on the GPU whose heights aren't known here yet, <see cref="Stale"/> one whose
	/// heights are but whose errors aren't. <see cref="LooseBounds"/> is for shaders that may move vertices anywhere in the
	/// terrain's height range. Nodes finer than <see cref="SubdividedLevels"/> can draw a mesh subdivided <see cref="Density"/>
	/// times. <see cref="MaxNodes"/> is roughly how many nodes there may be, in the camera's sight or not.
	/// </summary>
	public readonly record struct View( Vector3 Camera, float UnitsPerTexel, float HeightScale, float HeightMargin, Vector3 Scale, float ProjectionScale, float PixelError,
		float DisplacementDistance, RectInt? Dirty, RectInt? Stale = null, bool Orthographic = false, bool LooseBounds = false,
		int SubdividedLevels = 0, int Density = 1, int MaxNodes = int.MaxValue );

	/// <summary>A selected node and its local bounds.</summary>
	public struct Node
	{
		public Meshlet Meshlet;
		public Vector3 Mins, Maxs;

		/// <summary>Draws the subdivided mesh.</summary>
		public bool Subdivided;
	}

	// Subdivided is a leaf too
	private const byte Leaf = 1, Split = 2, Subdivided = 3;

	// What each node is, per level, row-major. Neighbours are looked up for every leaf, too often for a hash set.
	private byte[][] _state = [];
	private int _resolution;

	// Every node that was a leaf at some point: those split since aren't Leaf in _state
	private readonly List<long> _leaves = new();
	private readonly Stack<long> _work = new();

	// Nodes whose error shows, waiting to be split: lists by error, 128 to each doubling of it, of one-based indices
	private struct Candidate
	{
		public long Key;
		public float Error;
		public int Next;
	}

	private readonly List<Candidate> _candidates = new();
	private readonly int[] _byError = new int[1 << 15];

	private static int ErrorList( float error ) => BitConverter.SingleToInt32Bits( error ) >> 16;

	/// <summary>The last selection's leaves.</summary>
	public List<Node> Nodes { get; } = new();

	private static long Key( int level, int x, int y ) => ((long)level << 48) | ((long)y << 24) | (uint)x;
	private static (int Level, int X, int Y) Unpack( long key ) => ((int)(key >> 48), (int)(key & 0xFFFFFF), (int)((key >> 24) & 0xFFFFFF));

	private static readonly (int X, int Y, uint Edge)[] Directions = [(-1, 0, EdgeMinX), (1, 0, EdgeMaxX), (0, -1, EdgeMinY), (0, 1, EdgeMaxY)];

	private void Reset( TerrainHeightBounds bounds )
	{
		if ( _resolution == bounds.Resolution )
		{
			foreach ( var level in _state ) Array.Clear( level );
			return;
		}

		_resolution = bounds.Resolution;
		_state = new byte[bounds.Levels][];
		for ( int level = 0; level < _state.Length; level++ )
			_state[level] = new byte[bounds.Tiles( level ) * bounds.Tiles( level )];
	}

	private static ref byte State( byte[][] state, TerrainHeightBounds bounds, int level, int x, int y ) => ref state[level][y * bounds.Tiles( level ) + x];

	public void Select( TerrainHeightBounds bounds, TerrainLodTree tree, in View view, TerrainHoles holes = null )
	{
		Reset( bounds );
		_leaves.Clear();
		_work.Clear();
		Nodes.Clear();

		if ( tree is not null && tree.Resolution != bounds.Resolution ) tree = null;
		if ( holes is not null && (holes.Resolution != bounds.Resolution || !holes.Any) ) holes = null;

		Refine( bounds, tree, holes, view );
		Balance( bounds );
		Subdivide( bounds, view );

		foreach ( var key in _leaves )
		{
			var (level, x, y) = Unpack( key );
			byte state = State( _state, bounds, level, x, y );
			if ( state == Split || IsEmpty( holes, view, level, x, y ) ) continue;

			uint edges = 0, plain = 0;
			foreach ( var d in Directions )
			{
				int nx = x + d.X, ny = y + d.Y;
				if ( nx < 0 || ny < 0 || nx >= bounds.Tiles( level ) || ny >= bounds.Tiles( level ) ) continue;

				byte neighbour = State( _state, bounds, level, nx, ny );
				if ( neighbour == 0 )
				{
					edges |= d.Edge;
					if ( State( _state, bounds, level + 1, nx >> 1, ny >> 1 ) != Subdivided ) plain |= d.Edge;
				}
				else if ( neighbour == Leaf && state == Subdivided )
				{
					plain |= d.Edge;
				}
			}

			var (mins, maxs) = Box( bounds, view, level, x, y );
			if ( view.LooseBounds )
			{
				float slack = 2.0f * view.UnitsPerTexel * (1 << level);
				mins = new Vector3( mins.x - slack, mins.y - slack, MathF.Min( 0.0f, view.HeightScale ) - slack );
				maxs = new Vector3( maxs.x + slack, maxs.y + slack, MathF.Max( 0.0f, view.HeightScale ) + slack );
			}

			// Shaders compiled before a node's own distance decided its mesh know only the density the coarser level would have
			uint density = (uint)(level + 1 < view.SubdividedLevels ? view.Density : 1);
			Nodes.Add( new Node
			{
				Meshlet = new Meshlet
				{
					BlockOffset = new Vector2( x * Cells, y * Cells ),
					Level = level,
					Pad = edges | ((uint)Cells << 4) | (density << DensityShift) | (plain << PlainShift),
				},
				Mins = mins,
				Maxs = maxs,
				Subdivided = state == Subdivided,
			} );
		}
	}

	// Split the node whose error shows most, until none shows or there are as many nodes as there may be. What a budget leaves coarse is then
	// what shows least, and that changes only as gradually as the view does.
	private void Refine( TerrainHeightBounds bounds, TerrainLodTree tree, TerrainHoles holes, in View view )
	{
		_candidates.Clear();
		Array.Clear( _byError );

		int root = bounds.Levels - 1;
		State( _state, bounds, root, 0, 0 ) = Leaf;
		_leaves.Add( Key( root, 0, 0 ) );

		float error = root > 0 ? PixelError( bounds, tree, holes, view, root, 0, 0 ) : 0.0f;
		if ( !(error > view.PixelError) ) return;

		Add( Key( root, 0, 0 ), error );
		int nodes = 1;

		// A list that's begun is finished, or which of its nodes were split would depend on their order
		for ( int list = ErrorList( error ), last = ErrorList( view.PixelError ); list >= last && nodes < view.MaxNodes; list-- )
		{
			while ( _byError[list] is var index && index > 0 )
			{
				var node = _candidates[index - 1];
				_byError[list] = node.Next;

				var (level, x, y) = Unpack( node.Key );
				State( _state, bounds, level, x, y ) = Split;
				nodes--;

				int below = bounds.Tiles( --level );
				for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
				{
					for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
					{
						State( _state, bounds, level, cx, cy ) = Leaf;
						_leaves.Add( Key( level, cx, cy ) );
						if ( IsEmpty( holes, view, level, cx, cy ) ) continue;

						nodes++;
						if ( level == 0 ) continue;

						// Never more than its parent's, whose list is the last one that can be added to
						error = MathF.Min( node.Error, PixelError( bounds, tree, holes, view, level, cx, cy ) );
						if ( error > view.PixelError ) Add( Key( level, cx, cy ), error );
					}
				}
			}
		}

		void Add( long key, float error )
		{
			ref int first = ref _byError[ErrorList( error )];
			_candidates.Add( new Candidate { Key = key, Error = error, Next = first } );
			first = _candidates.Count;
		}
	}

	// Whether a node is all holes, as far as is known, so there's nothing of it to draw
	private static bool IsEmpty( TerrainHoles holes, in View view, int level, int x, int y ) =>
		holes is not null && holes.IsEmpty( level, x, y ) && !Overlaps( view.Dirty, level, x, y );

	// How many pixels a node's error covers from the camera
	private static float PixelError( TerrainHeightBounds bounds, TerrainLodTree tree, TerrainHoles holes, in View view, int level, int x, int y )
	{
		var (mins, maxs) = Box( bounds, view, level, x, y );

		// A coarse surface stays within its node's heights, which bounds the error while it isn't known
		float error;
		if ( Overlaps( view.Dirty, level, x, y ) ) error = MathF.Abs( view.HeightScale );
		else if ( tree is null || Overlaps( view.Stale, level, x, y ) ) error = maxs.z - mins.z - 2.0f * view.HeightMargin;
		else error = tree.Error( level, x, y ) * MathF.Abs( view.HeightScale );

		var c = view.Camera;
		var offset = new Vector3( Math.Clamp( c.x, mins.x, maxs.x ), Math.Clamp( c.y, mins.y, maxs.y ), Math.Clamp( c.z, mins.z, maxs.z ) ) - c;

		// Vertex displacement is relief the heightmap doesn't have. It fades over a square around the camera, however high that
		// is, snapped to two texels. Its error is unknown, so a node that's fine enough for its distance doesn't count it
		if ( DisplacementShows( view, MathF.Max( MathF.Abs( offset.x ), MathF.Abs( offset.y ) ), 1 << level ) ) error += view.HeightMargin;

		// Vertices cut holes, so a hole's edge can be off by a cell
		float worldError = error * MathF.Abs( view.Scale.z );
		if ( holes is not null && holes.HasEdge( level, x, y ) )
			worldError = MathF.Max( worldError, view.UnitsPerTexel * (1 << level) * MathF.Max( MathF.Abs( view.Scale.x ), MathF.Abs( view.Scale.y ) ) );

		float distance = MathF.Max( (offset * view.Scale).Length, 1e-3f );

		// Orthographic: a unit spans the same pixels at any distance
		return worldError * view.ProjectionScale / (view.Orthographic ? 1.0f : distance);
	}

	// Whether displacement, at a distance along the ground, asks for vertices closer together than this many texels
	private static bool DisplacementShows( in View view, float distance, int texels ) =>
		distance < MathF.Min( view.DisplacementDistance + 2.0f * view.UnitsPerTexel, DisplacementTexels * 0.5f * texels * view.UnitsPerTexel );

	// Whether a node should draw the subdivided mesh. Its extra vertices are on the triangles they subdivide until something
	// displaces them, so ground that's fine for its error, not for displacement, does without. A shader that isn't ours may
	// move them anywhere.
	private static bool WantsSubdivision( in View view, int level, int x, int y )
	{
		if ( view.Density <= 1 || level >= view.SubdividedLevels ) return false;
		if ( view.LooseBounds ) return true;
		if ( view.HeightMargin <= 0.0f ) return false;

		float size = (Cells << level) * view.UnitsPerTexel, reach = view.UnitsPerTexel * 0.5f + view.HeightMargin;
		float dx = MathF.Max( x * size - view.HeightMargin - view.Camera.x, view.Camera.x - (x + 1) * size - reach );
		float dy = MathF.Max( y * size - view.HeightMargin - view.Camera.y, view.Camera.y - (y + 1) * size - reach );
		return DisplacementShows( view, MathF.Max( MathF.Max( dx, dy ), 0.0f ), view.Density << level );
	}

	// Whether a node's vertices, or the texels beside them, are in a texel region
	private static bool Overlaps( RectInt? region, int level, int x, int y )
	{
		if ( region is not { } r ) return false;
		int size = Cells << level;
		int x0 = x * size, y0 = y * size;
		return x0 <= r.Right && x0 + size >= r.Left && y0 <= r.Bottom && y0 + size >= r.Top;
	}

	/// <summary>
	/// A node's local bounds. Its vertices are on texel centres, so they reach half a texel past its last cell. The heights
	/// take in the texels around it, which vertices average in shaders compiled when they stood on texel corners.
	/// </summary>
	private static (Vector3 Mins, Vector3 Maxs) Box( TerrainHeightBounds bounds, in View view, int level, int x, int y )
	{
		int size = Cells << level;
		int x0 = x * size, y0 = y * size;
		int x1 = Math.Min( x0 + size, bounds.Resolution ), y1 = Math.Min( y0 + size, bounds.Resolution );

		float low = 0.0f, high = 1.0f;
		if ( !Overlaps( view.Dirty, level, x, y ) && bounds.Query( x0 - 1, y0 - 1, x1 + 1, y1 + 1, out var lo, out var hi ) )
		{
			low = lo / 65535.0f;
			high = hi / 65535.0f;
		}

		float a = low * view.HeightScale, b = high * view.HeightScale, m = view.HeightMargin;
		return (new Vector3( x0 * view.UnitsPerTexel - m, y0 * view.UnitsPerTexel - m, MathF.Min( a, b ) - m ),
			new Vector3( MathF.Min( x1 + 0.5f, bounds.Resolution ) * view.UnitsPerTexel + m, MathF.Min( y1 + 0.5f, bounds.Resolution ) * view.UnitsPerTexel + m, MathF.Max( a, b ) + m ));
	}

	// A split node's children can hang off the map's far edge, where there's no node
	private bool IsSplit( TerrainHeightBounds bounds, int level, int x, int y ) =>
		x < bounds.Tiles( level ) && y < bounds.Tiles( level ) && State( _state, bounds, level, x, y ) == Split;

	// The two children of a node's neighbour along the edge they share. The second can hang off the map.
	private static (int Ax, int Ay, int Bx, int By) ChildrenAlong( int nx, int ny, int dx, int dy )
	{
		int ax = nx * 2 + (dx < 0 ? 1 : 0), ay = ny * 2 + (dy < 0 ? 1 : 0);
		return dx == 0 ? (ax, ay, ax + 1, ay) : (ax, ay, ax, ay + 1);
	}

	// Subdivide the leaves that want it, and every finer leaf beside one: an edge can be laid on a neighbour's with fewer
	// vertices, not one with more
	private void Subdivide( TerrainHeightBounds bounds, in View view )
	{
		if ( view.Density <= 1 ) return;

		foreach ( var key in _leaves )
		{
			var (level, x, y) = Unpack( key );
			ref byte state = ref State( _state, bounds, level, x, y );
			if ( state != Leaf || !WantsSubdivision( view, level, x, y ) ) continue;

			state = Subdivided;
			_work.Push( key );
		}

		while ( _work.TryPop( out var key ) )
		{
			var (level, x, y) = Unpack( key );
			foreach ( var d in Directions )
			{
				int nx = x + d.X, ny = y + d.Y;
				if ( nx < 0 || ny < 0 || !IsSplit( bounds, level, nx, ny ) ) continue;

				var (ax, ay, bx, by) = ChildrenAlong( nx, ny, d.X, d.Y );
				SubdivideLeaf( ax, ay );
				SubdivideLeaf( bx, by );
			}

			void SubdivideLeaf( int cx, int cy )
			{
				if ( cx >= bounds.Tiles( level - 1 ) || cy >= bounds.Tiles( level - 1 ) ) return;

				ref byte state = ref State( _state, bounds, level - 1, cx, cy );
				if ( state != Leaf ) return;

				state = Subdivided;
				_work.Push( Key( level - 1, cx, cy ) );
			}
		}
	}

	// Split leaves until no leaf borders one more than a level finer
	private void Balance( TerrainHeightBounds bounds )
	{
		foreach ( var key in _leaves ) _work.Push( key );

		while ( _work.TryPop( out var key ) )
		{
			var (level, x, y) = Unpack( key );
			if ( level < 2 || State( _state, bounds, level, x, y ) != Leaf ) continue;

			bool split = false;
			foreach ( var d in Directions )
			{
				int nx = x + d.X, ny = y + d.Y;
				if ( nx < 0 || ny < 0 || nx >= bounds.Tiles( level ) || ny >= bounds.Tiles( level ) ) continue;
				if ( State( _state, bounds, level, nx, ny ) != Split ) continue;

				// Split means leaves two levels finer than this one
				var (ax, ay, bx, by) = ChildrenAlong( nx, ny, d.X, d.Y );
				if ( IsSplit( bounds, level - 1, ax, ay ) || IsSplit( bounds, level - 1, bx, by ) )
				{
					split = true;
					break;
				}
			}

			if ( !split ) continue;

			State( _state, bounds, level, x, y ) = Split;

			int below = bounds.Tiles( level - 1 );
			for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
			{
				for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
				{
					State( _state, bounds, level - 1, cx, cy ) = Leaf;
					_leaves.Add( Key( level - 1, cx, cy ) );
					_work.Push( Key( level - 1, cx, cy ) );
				}
			}

			// A coarser neighbour now borders this node's children, two levels finer
			if ( level + 1 < bounds.Levels )
			{
				foreach ( var d in Directions )
				{
					int nx = x + d.X, ny = y + d.Y;
					if ( nx < 0 || ny < 0 || nx >= bounds.Tiles( level ) || ny >= bounds.Tiles( level ) ) continue;
					if ( State( _state, bounds, level + 1, nx >> 1, ny >> 1 ) == Leaf ) _work.Push( Key( level + 1, nx >> 1, ny >> 1 ) );
				}
			}
		}
	}

	/// <summary>
	/// The selected nodes whose bounds touch every plane's front side: those that draw the subdivided mesh in
	/// <paramref name="fine"/>, the rest in <paramref name="coarse"/>. For passes that don't displace vertices,
	/// <paramref name="plain"/> draws none of them subdivided. Returns the two counts.
	/// </summary>
	public static (int Fine, int Coarse) Cull( List<Node> nodes, ReadOnlySpan<Plane> planes, Span<Meshlet> fine, Span<Meshlet> coarse, bool plain = false )
	{
		int f = 0, c = 0;
		foreach ( var node in nodes )
		{
			if ( !Touches( planes, node.Mins, node.Maxs ) ) continue;

			var m = node.Meshlet;
			if ( node.Subdivided && !plain )
			{
				fine[f++] = m;
				continue;
			}

			// Every neighbour is plain too then
			if ( plain ) m.Pad = (m.Pad & ((1u << DensityShift) - 1)) | (1u << DensityShift);
			coarse[c++] = m;
		}

		return (f, c);
	}

	private static bool Touches( ReadOnlySpan<Plane> planes, Vector3 mins, Vector3 maxs )
	{
		foreach ( ref readonly var p in planes )
		{
			var n = p.Normal;

			// The corner furthest along the normal: behind the plane means the whole box is
			float far = (n.x < 0 ? mins.x : maxs.x) * n.x + (n.y < 0 ? mins.y : maxs.y) * n.y + (n.z < 0 ? mins.z : maxs.z) * n.z;
			if ( far - p.Distance < 0.0f ) return false;
		}

		return true;
	}

	/// <summary>
	/// Write the frustum's planes in the terrain's local space, so node bounds can be tested without transforming each one.
	/// Pass four entries for the side planes alone, or six to include the near and far planes.
	/// The normals aren't renormalized; only which side of a plane a point lies on is used.
	/// </summary>
	public static void ToLocalPlanes( in Frustum frustum, in Transform transform, Span<Plane> planes )
	{
		var inverse = transform.Rotation.Inverse;
		var scale = transform.Scale;
		var position = transform.Position;

		planes[0] = ToLocal( frustum.LeftPlane, inverse, scale, position );
		planes[1] = ToLocal( frustum.RightPlane, inverse, scale, position );
		planes[2] = ToLocal( frustum.TopPlane, inverse, scale, position );
		planes[3] = ToLocal( frustum.BottomPlane, inverse, scale, position );
		if ( planes.Length == 4 ) return;
		planes[4] = ToLocal( frustum.NearPlane, inverse, scale, position );
		planes[5] = ToLocal( frustum.FarPlane, inverse, scale, position );

		// World = Position + Rotation * (local * Scale), so n.world - d = (Scale * (Rotation^-1 * n)).local - (d - n.Position)
		static Plane ToLocal( in Plane p, Rotation inverse, Vector3 scale, Vector3 position ) => new()
		{
			Normal = (inverse * p.Normal) * scale,
			Distance = p.Distance - p.Normal.Dot( position ),
		};
	}
}
