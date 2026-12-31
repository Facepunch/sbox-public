using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Works out tangents the way the engine always has, from how the first texture coordinates lie on each triangle. Those a
/// file has are replaced.
/// </summary>
static class VertexTangents
{
	const float Smallest = 1e-12f;

	/// <summary>Sets the mesh's tangents, or leaves it without any if it has no normals or texture coordinates.</summary>
	public static void Calculate( VertexMesh mesh )
	{
		var normals = mesh.Streams.Find( x => x.Components == 3 && x.Semantic.StartsWith( "norm", StringComparison.OrdinalIgnoreCase ) );
		var coordinates = mesh.Streams.Find( x => x.Components == 2 && x.Semantic.StartsWith( "tex", StringComparison.OrdinalIgnoreCase ) )
			?? mesh.Streams.Find( x => x.Components == 3 && x.Semantic.StartsWith( "tex", StringComparison.OrdinalIgnoreCase ) );
		if ( normals is null || coordinates is null ) return;

		var tangents = mesh.Find( "tangent" );
		if ( tangents is not { Components: 4 } )
		{
			mesh.Streams.RemoveAll( x => x.Semantic.Equals( "tangent", StringComparison.OrdinalIgnoreCase ) );
			tangents = new( "tangent", 0, 4 );
			var last = mesh.Streams.FindLastIndex( x => x.Type == SourceStreamType.Float );
			mesh.Streams.Insert( last + 1, tangents );
		}
		tangents.Values = new float[mesh.VertexCount * 4];

		var along = new Vector3[mesh.VertexCount];
		var down = new Vector3[mesh.VertexCount];
		for ( var i = 0; i < mesh.Indices.Length; i += 3 )
		{
			var (a, b, c) = ((int)mesh.Indices[i], (int)mesh.Indices[i + 1], (int)mesh.Indices[i + 2]);
			var (s, t) = OfTriangle( mesh.Positions[a], mesh.Positions[b], mesh.Positions[c], coordinates.Vector2( a ), coordinates.Vector2( b ), coordinates.Vector2( c ) );
			along[a] += s;
			along[b] += s;
			along[c] += s;
			down[a] += t;
			down[b] += t;
			down[c] += t;
		}

		for ( var i = 0; i < mesh.VertexCount; i++ )
		{
			var normal = normals.Vector3( i );
			var (s, t) = (along[i], down[i]);

			// The coordinates don't lie on the surface at all, but anything is better than nothing
			if ( s.Length < Smallest || t.Length < Smallest ) (s, t) = Across( normal );

			var flipped = Vector3.Dot( Vector3.Cross( s, t ), normal ) < 0;
			t = flipped ? Vector3.Cross( s, normal ) : Vector3.Cross( normal, s );
			s = Normalize( flipped ? Vector3.Cross( normal, t ) : Vector3.Cross( t, normal ) );
			tangents.Values[i * 4] = s.x;
			tangents.Values[i * 4 + 1] = s.y;
			tangents.Values[i * 4 + 2] = s.z;
			tangents.Values[i * 4 + 3] = flipped ? -1 : 1;
		}
	}

	/// <summary>Which ways over a triangle each texture coordinate grows.</summary>
	static (Vector3 S, Vector3 T) OfTriangle( Vector3 a, Vector3 b, Vector3 c, Vector2 ta, Vector2 tb, Vector2 tc )
	{
		var (s1, t1, s2, t2) = (tb.x - ta.x, tb.y - ta.y, tc.x - ta.x, tc.y - ta.y);
		var area = s1 * t2 - t1 * s2;
		if ( !(Math.Abs( area ) > Smallest) ) return default;

		var (ab, ac) = (b - a, c - a);
		return (Normalize( -(t1 * ac - ab * t2) / area ), Normalize( -(ab * s2 - s1 * ac) / area ));
	}

	static (Vector3, Vector3) Across( Vector3 normal )
	{
		if ( Math.Abs( normal.x ) < 1e-3f && Math.Abs( normal.y ) < 1e-3f ) return (new( 0, -1, 0 ), new( -normal.z, 0, 0 ));

		var right = Normalize( Vector3.Cross( normal, Vector3.Up ) );
		return (right, Normalize( Vector3.Cross( right, normal ) ));
	}

	static Vector3 Normalize( Vector3 vector ) => vector.Length is > 0 and var length ? vector / length : vector;
}
