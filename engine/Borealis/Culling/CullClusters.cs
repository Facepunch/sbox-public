using Borealis.Gpu;
using System.Runtime.Intrinsics;
using System.Threading;

namespace Borealis;

/// <summary>
/// Bounds of each <see cref="Size"/> consecutive entries of a resident mesh list or aggregate, the last the remainder. The GPU
/// culls every entry with the view's frustum planes (<c>BoundsKept</c>), so a cluster whose box lies wholly outside a plane
/// holds no survivors: <see cref="Candidates"/> counts the entries that may survive, for sizing a cull's output. The size test,
/// receiver masks and settling filters only reject more, so ignoring them is conservative. Never changed once made.
/// </summary>
internal sealed class CullClusters
{
	/// <summary>Entries per cluster.</summary>
	public const int Size = 32;

	// Compute center and half extents in double before rounding once for SIMD. Open: an entry has
	// a nonfinite or negative bound, so the GPU's result can't be bounded and the cluster always counts.
	readonly struct Box( double cx, double cy, double cz, double ex, double ey, double ez, bool open )
	{
		public readonly float Cx = (float)cx, Cy = (float)cy, Cz = (float)cz, Ex = (float)ex, Ey = (float)ey, Ez = (float)ez;
		public readonly bool Open = open;
	}

	readonly Box[] boxes;
	readonly int count;

	/// <summary>Entries the clusters cover.</summary>
	public int Count => count;

	CullClusters( Box[] boxes, int count )
	{
		this.boxes = boxes;
		this.count = count;
	}

	public static CullClusters GetOrCreate( ref CullClusters cached, ReadOnlySpan<Vector3> centers, ReadOnlySpan<Vector3> extents )
	{
		if ( Volatile.Read( ref cached ) is { } existing ) return existing;
		var created = Create( centers, extents );
		return Interlocked.CompareExchange( ref cached, created, null ) ?? created;
	}

	static CullClusters Create( ReadOnlySpan<Vector3> centers, ReadOnlySpan<Vector3> extents )
	{
		if ( centers.Length != extents.Length ) throw new ArgumentException( "centers and extents differ in length" );

		var boxes = new Box[(centers.Length + Size - 1) / Size];
		for ( int c = 0; c < boxes.Length; c++ )
		{
			var start = c * Size;
			var end = Math.Min( start + Size, centers.Length );
			double minX = double.PositiveInfinity, minY = minX, minZ = minX;
			double maxX = double.NegativeInfinity, maxY = maxX, maxZ = maxX;
			var open = false;
			for ( int i = start; i < end; i++ )
			{
				var p = centers[i];
				var e = extents[i];

				// !(x >= 0) also catches NaN
				if ( !float.IsFinite( p.x + p.y + p.z + e.x + e.y + e.z ) || !(e.x >= 0 && e.y >= 0 && e.z >= 0) )
				{
					open = true;
					break;
				}

				minX = Math.Min( minX, (double)p.x - e.x ); maxX = Math.Max( maxX, (double)p.x + e.x );
				minY = Math.Min( minY, (double)p.y - e.y ); maxY = Math.Max( maxY, (double)p.y + e.y );
				minZ = Math.Min( minZ, (double)p.z - e.z ); maxZ = Math.Max( maxZ, (double)p.z + e.z );
			}

			boxes[c] = open
				? new Box( 0, 0, 0, 0, 0, 0, true )
				: new Box( (minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5, (maxX - minX) * 0.5, (maxY - minY) * 0.5, (maxZ - minZ) * 0.5, false );
		}

		return new CullClusters( boxes, centers.Length );
	}

	/// <summary>
	/// How many entries lie in clusters the view's six planes (<see cref="GpuContext.GpuDrivenCull.Left"/> to
	/// <see cref="GpuContext.GpuDrivenCull.Far"/>, not its <c>WorldToClip</c>) don't reject: an upper bound of what the GPU keeps.
	/// A plane rejects a cluster only past a margin that covers the GPU's float rounding; a nonfinite plane or invalid entry rejects nothing.
	/// </summary>
	public int Candidates( in Planes planes )
	{
		var candidates = 0;
		for ( int c = 0; c < boxes.Length; c++ )
		{
			if ( boxes[c].Open || !Rejects( in planes, in boxes[c] ) ) candidates += Math.Min( Size, count - c * Size );
		}

		return candidates;
	}

	// One plane per lane. The two unused lanes have zero distance and never reject.
	public readonly struct Planes( in GpuContext.GpuDrivenCull view )
	{
		internal readonly Vector256<float> X = Vector256.Create( view.Left.x, view.Right.x, view.Bottom.x, view.Top.x, view.Near.x, view.Far.x, 0, 0 );
		internal readonly Vector256<float> Y = Vector256.Create( view.Left.y, view.Right.y, view.Bottom.y, view.Top.y, view.Near.y, view.Far.y, 0, 0 );
		internal readonly Vector256<float> Z = Vector256.Create( view.Left.z, view.Right.z, view.Bottom.z, view.Top.z, view.Near.z, view.Far.z, 0, 0 );
		internal readonly Vector256<float> W = Vector256.Create( view.Left.w, view.Right.w, view.Bottom.w, view.Top.w, view.Near.w, view.Far.w, 0, 0 );
	}

	// Allow for rounding on both CPU and GPU, even when large terms cancel. Invalid and overflowing lanes fail open.
	static bool Rejects( in Planes planes, in Box box )
	{
		var x = planes.X * box.Cx;
		var y = planes.Y * box.Cy;
		var z = planes.Z * box.Cz;
		var radius = Vector256.Abs( planes.X ) * box.Ex + Vector256.Abs( planes.Y ) * box.Ey + Vector256.Abs( planes.Z ) * box.Ez;
		var distance = x + y + z + planes.W + radius;
		var magnitude = Vector256.Abs( x ) + Vector256.Abs( y ) + Vector256.Abs( z ) + Vector256.Abs( planes.W ) + radius;
		var outside = Vector256.LessThan( distance, magnitude * -1.1e-5f - Vector256.Create( 1e-36f ) );
		return (outside & Vector256.LessThan( magnitude, Vector256.Create( float.MaxValue * 0.99999f ) )).ExtractMostSignificantBits() != 0;
	}
}
