using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// Merges a hull's faces two at a time, the pair that turns the least for its area first, until one is left. Any number of
/// planes can then be had from it. It can do another hull after that, and then uses the same memory.
/// </summary>
sealed class FaceClusters
{
	/// <summary>One of the hull's faces, or two clusters made into one.</summary>
	sealed class Cluster
	{
		public int Index;
		public (int A, int B) Children;

		/// <summary>Sums over its faces, by area.</summary>
		public Vector3 Normal;
		public float Offset;
		public float Area;

		/// <summary>How much more than this plane its edges move when it turns: a sharp edge moves a long way.</summary>
		public float Leverage;

		public readonly Heap<(float Cost, Cluster Other)> Links = new( ( a, b ) => a.Cost > b.Cost );
		public int Place;

		public float BestCost => Links.Count > 0 ? Links.First.Cost : float.MaxValue;

		public int FindLink( Cluster other )
		{
			for ( var i = 0; i < Links.Count; i++ )
			{
				if ( Links[i].Other == other ) return i;
			}
			return -1;
		}
	}

	/// <summary>Sharper than what can be merged, so its cost is more than that of anything that can.</summary>
	const float TooSharp = 90;

	readonly Pool<Cluster> pool = new();
	readonly List<Cluster> clusters = [];
	readonly List<Cluster> neighbours = [];
	readonly List<bool> used = [];
	readonly List<FacePlane> planes = [];
	int faceCount;
	float maxTangent;
	readonly Heap<Cluster> queue = new( ( a, b ) => a.BestCost > b.BestCost, ( cluster, place ) => cluster.Place = place );

	/// <summary>The middle of the hull, which planes are relative to.</summary>
	public Vector3 Center { get; private set; }

	/// <summary>Merges the faces of a hull.</summary>
	/// <param name="hull">What the planes are from.</param>
	/// <param name="maxTangent">Planes with a smaller angle between them are merged however many there may be.</param>
	public void Merge( QuickHull hull, float maxTangent )
	{
		this.maxTangent = maxTangent;
		Center = hull.Center;
		faceCount = hull.Faces.Count;
		queue.Clear();
		clusters.Clear();
		pool.Reset();

		foreach ( var face in hull.Faces )
		{
			var cluster = Create( face.Area * face.Plane.Normal, face.Area * face.Plane.Distance( Center ) * -1, face.Area, 1 );
			foreach ( var edge in face.Edges ) cluster.Leverage = MathF.Max( cluster.Leverage, LeverageOf( edge.Twin.Face.Plane.Normal, face.Plane.Normal ) );
		}
		foreach ( var face in hull.Faces )
		{
			foreach ( var edge in face.Edges )
			{
				var (one, other) = (clusters[edge.Twin.Face.Index], clusters[face.Index]);
				if ( one.FindLink( other ) < 0 ) Link( one, other );
			}
		}

		foreach ( var cluster in clusters ) queue.Add( cluster );
		while ( queue.Count > 1 && queue.First.Links.Count > 0 ) MergeBest();
	}

	Cluster Create( Vector3 normal, float offset, float area, float leverage )
	{
		var cluster = pool.Take();
		cluster.Index = clusters.Count;
		cluster.Children = default;
		cluster.Normal = normal;
		cluster.Offset = offset;
		cluster.Area = area;
		cluster.Leverage = leverage;
		cluster.Links.Clear();
		cluster.Place = -1;
		clusters.Add( cluster );
		return cluster;
	}

	/// <summary>How far an edge moves when one of its planes turns, against how far it does at a right angle.</summary>
	float LeverageOf( Vector3 a, Vector3 b )
	{
		var cosine = -Geometry.Dot( a, b );
		if ( cosine <= 0 ) return 1;
		var sine = Geometry.Length( Geometry.Cross( a, b ) );
		return sine <= 1e-8f + cosine * maxTangent ? 1e12f : 1 / (sine - cosine * maxTangent);
	}

	static float Tangent( Vector3 a, Vector3 b )
	{
		var cosine = Geometry.Dot( a, b );
		var sine = Geometry.Length( Geometry.Cross( a, b ) );
		return cosine <= 1e-12f * (sine + 1e-6f) ? 1e12f : sine / cosine;
	}

	float CostOf( Cluster a, Cluster b )
	{
		var normal = a.Normal + b.Normal;
		var (errorA, errorB) = (Tangent( a.Normal, normal ) * a.Leverage, Tangent( b.Normal, normal ) * b.Leverage);
		var cost = MathF.Log( errorA * a.Area + errorB * b.Area );
		return errorA > maxTangent || errorB > maxTangent ? cost + TooSharp : cost;
	}

	void Link( Cluster a, Cluster b )
	{
		var cost = CostOf( a, b );
		a.Links.Add( (cost, b) );
		b.Links.Add( (cost, a) );
	}

	void MergeBest()
	{
		var a = queue.TakeFirst();
		var b = a.Links.First.Other;
		queue.RemoveAt( b.Place );

		var parent = Create( a.Normal + b.Normal, a.Offset + b.Offset, a.Area + b.Area, MathF.Max( a.Leverage, b.Leverage ) );
		parent.Children = (a.Index, b.Index);

		neighbours.Clear();
		foreach ( var child in (ReadOnlySpan<Cluster>)[a, b] )
		{
			for ( var i = 0; i < child.Links.Count; i++ )
			{
				var other = child.Links[i].Other;
				if ( other == a || other == b ) continue;
				if ( !neighbours.Contains( other ) ) neighbours.Add( other );
				other.Links.RemoveAt( other.FindLink( child ) );
			}
		}

		var normal = Geometry.Normalized( parent.Normal );
		foreach ( var other in neighbours )
		{
			var leverage = LeverageOf( Geometry.Normalized( other.Normal ), normal );
			other.Leverage = MathF.Max( other.Leverage, leverage );
			parent.Leverage = MathF.Max( parent.Leverage, leverage );
		}
		foreach ( var other in neighbours ) Link( other, parent );
		foreach ( var other in neighbours ) queue.Update( other.Place );
		queue.Add( parent );
	}

	/// <summary>At most this many planes, if that's 4 or more, relative to <see cref="Center"/>. They're good until the next call.</summary>
	public ReadOnlySpan<FacePlane> PlanesFor( int limit )
	{
		used.Clear();
		for ( var i = 0; i < clusters.Count; i++ ) used.Add( i < faceCount );
		var count = faceCount;

		MergeFlat( ref count );
		if ( count > limit )
		{
			// Clusters are in the order they were made in, so the ones that change the least are first
			for ( var i = faceCount; i < clusters.Count && count > limit; i++ ) TryUse( clusters[i], ref count );
			MergeFlat( ref count );
		}

		planes.Clear();
		foreach ( var cluster in clusters )
		{
			var length = Geometry.Length( cluster.Normal );
			if ( used[cluster.Index] && length >= 1e-6f ) planes.Add( new( Geometry.Divide( cluster.Normal, length ), cluster.Offset / cluster.Area ) );
		}
		return CollectionsMarshal.AsSpan( planes );
	}

	void MergeFlat( ref int count )
	{
		for ( var i = faceCount; i < clusters.Count && count > 4; i++ )
		{
			var (a, b) = (clusters[clusters[i].Children.A], clusters[clusters[i].Children.B]);
			var cosine = Geometry.Dot( a.Normal, b.Normal );
			var allowed = maxTangent / ((1 + maxTangent) * MathF.Max( a.Leverage, b.Leverage ));
			if ( cosine > 0 && Geometry.Length( Geometry.Cross( a.Normal, b.Normal ) ) < allowed * cosine ) TryUse( clusters[i], ref count );
		}
	}

	void TryUse( Cluster cluster, ref int count )
	{
		var (a, b) = cluster.Children;
		if ( !used[a] || !used[b] ) return;
		used[a] = used[b] = false;
		used[cluster.Index] = true;
		count--;
	}
}
