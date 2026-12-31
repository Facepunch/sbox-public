using Sandbox.AssetCompiler.Sources;
using Sandbox.ConvexHulls;

namespace Sandbox.AssetCompiler.Physics;

sealed partial record PhysicsGeometry
{
	/// <summary>A mesh of a model file in the file's space and units, as its bind pose has it.</summary>
	public static PhysicsGeometry From( SourceScene scene, SourceMesh mesh ) => From( mesh, scene.WorldOf( mesh.Node ) );

	/// <summary>A mesh's front faces, moved to where it is.</summary>
	public static PhysicsGeometry From( SourceMesh mesh, Transform world )
	{
		var triangles = new List<int>( mesh.Corners.Length );
		var groups = new List<int>( mesh.Corners.Length / 3 );
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			for ( var i = 2; i < mesh.FaceSizes[face]; i++ )
			{
				triangles.AddRange( mesh.Corners[first], mesh.Corners[first + i - 1], mesh.Corners[first + i] );
				groups.Add( mesh.FaceMaterials.Length > 0 ? mesh.FaceMaterials[face] : 0 );
			}
		}
		return new( [.. mesh.Positions.Select( x => world.PointToWorld( x ) )], [.. triangles] ) { Groups = [.. groups] };
	}

	/// <summary>What all of it takes up, or null if it has no vertices.</summary>
	internal static BBox? BoundsOf( PhysicsGeometry[] geometry )
	{
		BBox? all = null;
		foreach ( var part in geometry )
		{
			if ( part.Vertices.Length == 0 ) continue;
			var (min, max) = ConvexHulls.Geometry.Bounds( part.Vertices );
			all = all is { } have ? have.AddBBox( new( min, max ) ) : new( min, max );
		}
		return all;
	}

	/// <summary>Triangles that face the other way.</summary>
	internal static int[] Turned( int[] triangles )
	{
		var turned = (int[])triangles.Clone();
		for ( var i = 0; i < turned.Length; i += 3 ) (turned[i + 1], turned[i + 2]) = (turned[i + 2], turned[i + 1]);
		return turned;
	}

	/// <summary>The vertices of each set of triangles that are joined by their vertices, in the order of their first triangles.</summary>
	internal IEnumerable<Vector3[]> Elements()
	{
		var parents = new int[Vertices.Length];
		for ( var i = 0; i < parents.Length; i++ ) parents[i] = i;
		for ( var i = 0; i < Triangles.Length; i += 3 )
		{
			for ( var corner = 1; corner < 3; corner++ ) parents[Root( Triangles[i + corner] )] = Root( Triangles[i] );
		}

		var elements = new Dictionary<int, List<Vector3>>();
		var added = new bool[Vertices.Length];
		foreach ( var vertex in Triangles )
		{
			if ( added[vertex] ) continue;
			added[vertex] = true;
			var root = Root( vertex );
			if ( !elements.TryGetValue( root, out var element ) ) elements.Add( root, element = [] );
			element.Add( Vertices[vertex] );
		}
		return elements.Values.Select( x => x.ToArray() );

		int Root( int vertex )
		{
			while ( parents[vertex] != vertex ) vertex = parents[vertex] = parents[parents[vertex]];
			return vertex;
		}
	}

	/// <summary>Each group with fewer triangles.</summary>
	/// <param name="maxVertices">Fewer than 3 is no limit.</param>
	/// <param name="maxError">How far the surface may move.</param>
	internal IEnumerable<(Vector3[] Vertices, int[] Triangles)> Simplified( int maxVertices, float maxError )
	{
		// Errors are squares of distances
		var limits = new MeshSimplifier.Limits( maxError * maxError, maxVertices >= 3 ? maxVertices : int.MaxValue );
		var groups = Enumerable.Range( 0, Triangles.Length / 3 ).GroupBy( x => Groups?[x] ?? 0 ).OrderBy( x => x.Key );
		foreach ( var group in groups )
		{
			var places = new Dictionary<int, int>();
			var vertices = new List<Vector3>();
			var triangles = new List<int>();
			foreach ( var corner in group.SelectMany( x => new[] { Triangles[x * 3], Triangles[x * 3 + 1], Triangles[x * 3 + 2] } ) )
			{
				if ( !places.TryGetValue( corner, out var place ) )
				{
					places.Add( corner, place = vertices.Count );
					vertices.Add( Vertices[corner] );
				}
				triangles.Add( place );
			}
			yield return MeshSimplifier.Simplify( [.. vertices], [.. triangles], limits );
		}
	}
}
