using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox.ConvexHulls;

/// <summary>Makes convex hulls for collision out of any points. It keeps its memory for the next one.</summary>
sealed class HullBuilder
{
	/// <summary>Points this fraction of the hull's size apart are one.</summary>
	public const float WeldTolerance = 100 * 1.1920929e-7f;

	/// <summary>How often a hull is simplified further when making it again from its vertices adds too many faces.</summary>
	const int MostTries = 8;

	/// <summary>A builder nobody's using, for as long as nothing else needs the memory.</summary>
	static WeakReference<HullBuilder> spare;

	readonly QuickHull hull = new();
	readonly QuickHull remade = new();
	readonly List<Vector3> thick = [];
	readonly List<Vector3> positions = [];
	HullQuadricSimplifier quadricSimplifier;
	HullVertexRemover vertexRemover;
	HullFaceMerger faceMerger;

	/// <summary>
	/// The vertices of the simplified hull of these points, or null when there's none. The hull the engine makes from them
	/// stays within the limits too.
	/// </summary>
	public static Vector3[] Simplify( ReadOnlySpan<Vector3> points, HullOptions options )
	{
		if ( Interlocked.Exchange( ref spare, null ) is not { } reference || !reference.TryGetTarget( out var builder ) )
		{
			builder = new HullBuilder();
			reference = new WeakReference<HullBuilder>( builder );
		}

		var vertices = builder.BuildToRemake( points, options )?.Positions;
		Volatile.Write( ref spare, reference );
		return vertices;
	}

	/// <summary>
	/// A simplified face's corners are only nearly in its plane, so a hull that's made from its vertices again can have more
	/// faces than this one.
	/// </summary>
	QuickHull BuildToRemake( ReadOnlySpan<Vector3> points, HullOptions options )
	{
		var tighter = options;
		for ( var tries = 1; ; tries++ )
		{
			var simple = Build( points, tighter, out _ );
			if ( simple is null || options.Simplification == HullSimplification.None || tries == MostTries || IsTooComplex( simple, options ) ) return simple;

			positions.Clear();
			foreach ( var vertex in simple.Vertices ) positions.Add( vertex.Position );
			if ( !remade.Build( CollectionsMarshal.AsSpan( positions ), WeldTolerance ) || !IsTooComplex( remade, options ) ) return simple;

			tighter = tighter with
			{
				MaxFaces = Tighter( remade.Faces.Count, options.FaceLimit, tighter.FaceLimit ),
				MaxHalfEdges = Tighter( remade.HalfEdgeCount, options.HalfEdgeLimit, tighter.HalfEdgeLimit ),
				MaxVertices = Tighter( remade.Vertices.Count, options.VertexLimit, tighter.VertexLimit ),
			};
		}

		static bool IsTooComplex( QuickHull hull, HullOptions options ) => hull.Exceeds( options.FaceLimit, options.HalfEdgeLimit, options.VertexLimit );

		static int Tighter( int count, int limit, int current ) => count > limit ? Math.Max( 4, current - 1 - current / 8 ) : current;
	}

	/// <summary>
	/// The hull of these points, simplified, however complex it is. Null when there's none, and then the error says why.
	/// It's only good until this makes another.
	/// </summary>
	public QuickHull Build( ReadOnlySpan<Vector3> points, HullOptions options, out string error )
	{
		error = null;
		var weld = MathF.Max( WeldTolerance, options.Precision );
		if ( !hull.Build( points, weld ) )
		{
			// Points in a plane, or on a line, get a thickness
			thick.Clear();
			foreach ( var point in points )
			{
				thick.Add( point );
				thick.Add( point + new Vector3( 1, 0, 0 ) );
				thick.Add( point + new Vector3( 0, 1, 0 ) );
				thick.Add( point + new Vector3( 0, 0, 1 ) );
			}
			if ( !hull.Build( CollectionsMarshal.AsSpan( thick ), weld ) )
			{
				error = points.IsEmpty ? "Empty hull" : hull.Error;
				return null;
			}
		}

		return options.Simplification switch
		{
			HullSimplification.Quadric => (quadricSimplifier ??= new()).Simplify( hull, options ),
			HullSimplification.RemoveVertices => (vertexRemover ??= new()).Simplify( hull, options ),
			HullSimplification.MergeFaces => (faceMerger ??= new()).Simplify( hull, options ),
			_ => null,
		} ?? hull;
	}
}
