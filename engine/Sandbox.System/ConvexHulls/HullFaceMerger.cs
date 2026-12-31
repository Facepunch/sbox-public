using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// Simplifies a hull by merging faces with their neighbours, the pair that changes its volume the least first. What's
/// left are planes, and the hull is what's inside them, so it can stick out past the original at its corners.
/// </summary>
sealed class HullFaceMerger
{
	/// <summary>Some of the original's surface, which one plane stands in for.</summary>
	sealed class Region
	{
		public Border First;
		public FacePlane Plane;
		public Patch Patch;

		/// <summary>The original's vertices around and inside it, sorted.</summary>
		public List<int> Vertices = [];

		public BorderLoop Borders => new( First );
	}

	/// <summary>One side of an edge between two regions. Of the two, one is in the queue.</summary>
	sealed class Border
	{
		public Border Next, Previous, Twin;
		public Region Region;
		public Merge Merge;
		public int Place;
	}

	/// <summary>The edges around a region.</summary>
	struct BorderLoop
	{
		readonly Border first;
		Border next;

		public BorderLoop( Border first ) => this.first = next = first;

		public Border Current { get; private set; }

		public readonly BorderLoop GetEnumerator() => this;

		public bool MoveNext()
		{
			if ( next is null ) return false;
			Current = next;
			next = next.Next == first ? null : next.Next;
			return true;
		}
	}

	/// <summary>What merging the regions either side of an edge comes to.</summary>
	/// <param name="Plane">What stands in for both.</param>
	/// <param name="IsFlat">The angle between them is small enough to merge them whether or not the hull has to get simpler.</param>
	/// <param name="Distance">How far the surface moves at most.</param>
	/// <param name="Volume">Roughly how much volume that adds and removes.</param>
	readonly record struct Merge( FacePlane Plane, bool IsFlat, float Distance, float Volume );

	/// <summary>The area, direction and middle of a piece of surface.</summary>
	readonly record struct Patch( Vector3 Normal, float Area, Vector3 Center )
	{
		public static Patch Triangle( Vector3 a, Vector3 b, Vector3 c )
		{
			const float smallest = 1.1920929e-7f * 1.1920929e-7f;
			var normal = Geometry.Cross( b - a, c - a ) * 0.5f;
			var area = Geometry.Length( normal );
			return area < smallest ? new( new Vector3( 0, 0, smallest ), smallest, Geometry.Divide( a + b + c, 3 ) ) : new( normal, area, Geometry.Divide( a + b + c, 3 ) );
		}

		public static Patch operator +( Patch a, Patch b )
		{
			var area = a.Area + b.Area;
			return area > 0 ? new( a.Normal + b.Normal, area, Geometry.Divide( a.Center * a.Area + b.Center * b.Area, area ) ) : a;
		}

		public FacePlane Plane
		{
			get
			{
				var normal = Geometry.Normalized( Normal );
				return new( normal, Geometry.Dot( normal, Center ) );
			}
		}
	}

	readonly Pool<Region> regionPool = new();
	readonly Pool<Border> borderPool = new();
	readonly List<Vector3> vertices = [];
	readonly List<Region> regions = [];
	readonly List<Border> borders = [];
	readonly List<FacePlane> planes = [];
	readonly Heap<Border> queue = new( IsWorse, ( border, place ) => border.Place = place );
	List<int> union = [];

	HullOptions options;
	float flatSine;
	Vector3 origin;

	/// <summary>The last hull that worked, and room for the next.</summary>
	QuickHull current = new(), next = new();
	readonly QuickHull dual = new();
	bool hasCurrent, isCurrent;

	/// <summary>The simplified hull, or null if it can't be. It's only good until this makes another.</summary>
	public QuickHull Simplify( QuickHull source, HullOptions options )
	{
		Load( source, options );
		Run();
		TryUpdate();
		return hasCurrent ? current : null;
	}

	void Load( QuickHull source, HullOptions options )
	{
		this.options = options;
		flatSine = MathF.Sin( options.FaceMergeAngle.DegreeToRadian() );
		hasCurrent = isCurrent = false;
		queue.Clear();
		regions.Clear();
		borders.Clear();
		regionPool.Reset();
		borderPool.Reset();

		origin = source.Center;
		vertices.Clear();
		foreach ( var vertex in source.Vertices ) vertices.Add( vertex.Position - origin );

		foreach ( var face in source.Faces )
		{
			var region = regionPool.Take();
			region.First = null;
			region.Patch = default;
			var around = region.Vertices;
			around.Clear();

			Border previous = null;
			foreach ( var edge in face.Edges )
			{
				var border = borderPool.Take();
				border.Region = region;
				border.Previous = previous;
				border.Place = -1;
				if ( previous is null ) region.First = border;
				else previous.Next = border;
				previous = border;

				edge.Index = borders.Count;
				borders.Add( border );
				around.Add( edge.Origin.Index );
			}
			region.First.Previous = previous;
			previous.Next = region.First;

			for ( var i = 2; i < around.Count; i++ ) region.Patch += Patch.Triangle( vertices[around[0]], vertices[around[i - 1]], vertices[around[i]] );
			region.Plane = new( face.Plane.Normal, Geometry.Dot( face.Plane.Normal, region.Patch.Center ) );
			around.Sort();
			regions.Add( region );
		}

		foreach ( var face in source.Faces )
		{
			foreach ( var edge in face.Edges ) borders[edge.Index].Twin = borders[edge.Twin.Index];
		}

		// They're in the order of the regions
		foreach ( var border in borders )
		{
			if ( border.Twin.Place >= 0 ) continue;
			border.Merge = border.Twin.Merge = Cost( border.Region, border.Twin.Region );
			queue.Add( border );
		}
	}

	static bool IsWorse( Border a, Border b ) =>
		a.Merge.IsFlat != b.Merge.IsFlat ? b.Merge.IsFlat : a.Merge.Volume > b.Merge.Volume;

	void Run()
	{
		while ( queue.Count > 0 && regions.Count > 4 )
		{
			var border = queue.First;
			var wanted = regions.Count > options.FaceLimit || border.Merge.IsFlat
				|| (options.Precision > 0 && border.Merge.Distance < options.Precision)
				|| IsTooComplex();
			if ( !wanted || !TryMerge( border ) ) return;
		}
	}

	bool IsTooComplex() => TryUpdate() && current.Exceeds( options.FaceLimit, options.HalfEdgeLimit, options.VertexLimit );

	/// <summary>Makes the hull inside the planes there are now. If that fails the last one that worked stays.</summary>
	bool TryUpdate()
	{
		if ( isCurrent && hasCurrent ) return true;

		planes.Clear();
		foreach ( var region in regions )
		{
			var normal = region.Plane.Normal;
			planes.Add( new( normal, MathF.Max( Geometry.Dot( normal, origin ), Geometry.Dot( normal, region.Patch.Center + origin ) ) ) );
		}

		if ( !next.BuildFromPlanes( CollectionsMarshal.AsSpan( planes ), options.Precision, origin, dual ) ) return false;
		(current, next) = (next, current);
		return hasCurrent = isCurrent = true;
	}

	Merge Cost( Region a, Region b )
	{
		var patch = a.Patch + b.Patch;
		var plane = patch.Plane;
		var sine = Geometry.Length( Geometry.Cross( a.Plane.Normal, b.Plane.Normal ) );

		var (min, max) = (float.MaxValue, float.MinValue);
		foreach ( var region in (ReadOnlySpan<Region>)[a, b] )
		{
			foreach ( var vertex in region.Vertices )
			{
				var distance = plane.Distance( vertices[vertex] );
				min = MathF.Min( min, distance );
				max = MathF.Max( max, distance );
			}
		}
		(min, max) = (MathF.Abs( min ), MathF.Abs( max ));
		return new( plane, flatSine > 0 && sine <= flatSine, MathF.Max( min, max ), (max + min) * patch.Area );
	}

	bool TryMerge( Border border )
	{
		var region = border.Region;
		var other = border.Twin.Region;
		var plane = border.Merge.Plane;
		Dequeue( region );
		Dequeue( other );

		foreach ( var each in other.Borders ) each.Region = region;
		region.First = border.Next;
		Unlink( border );
		region.Plane = plane;
		region.Patch += other.Patch;
		Union( region.Vertices, other.Vertices, union );
		(region.Vertices, union) = (union, region.Vertices);
		regions.Remove( other );
		isCurrent = false;

		// The two may have shared more edges next to that one, which now stick into the region
		while ( FindLoose( region ) is { } loose )
		{
			if ( loose.Next == loose.Twin && loose.Previous == loose.Twin ) return false;
			while ( region.First == loose || region.First == loose.Twin ) region.First = region.First.Next;
			Unlink( loose );
		}

		foreach ( var each in region.Borders )
		{
			if ( each.Twin.Region == region ) return false;
			each.Merge = each.Twin.Merge = Cost( region, each.Twin.Region );
			queue.Add( each );
		}
		return true;
	}

	void Dequeue( Region region )
	{
		foreach ( var border in region.Borders )
		{
			if ( border.Place >= 0 ) queue.RemoveAt( border.Place );
			if ( border.Twin.Place >= 0 ) queue.RemoveAt( border.Twin.Place );
		}
	}

	static Border FindLoose( Region region )
	{
		foreach ( var border in region.Borders )
		{
			if ( border.Next == border.Twin || border.Previous == border.Twin ) return border;
		}
		return null;
	}

	/// <summary>Takes both sides of an edge out of the loops they're in.</summary>
	static void Unlink( Border border )
	{
		var twin = border.Twin;
		var (previous, next) = (border.Previous, border.Next);
		(previous.Next, twin.Next.Previous) = (twin.Next, previous);
		(twin.Previous.Next, next.Previous) = (next, twin.Previous);
	}

	static void Union( List<int> a, List<int> b, List<int> all )
	{
		all.Clear();
		var (i, k) = (0, 0);
		while ( i < a.Count || k < b.Count )
		{
			var next = k == b.Count || (i < a.Count && a[i] <= b[k]) ? a[i] : b[k];
			if ( i < a.Count && a[i] == next ) i++;
			if ( k < b.Count && b[k] == next ) k++;
			all.Add( next );
		}
	}
}
