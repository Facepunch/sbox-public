using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>Makes what a document has for a mesh that's in it rather than in a model file: its RenderPrimitiveMesh's "mesh".</summary>
public static class PrimitiveMeshWriter
{
	/// <param name="mesh">In the model's space, with its materials' paths. Its first normals and texture coordinates are kept.</param>
	public static Kv3Value Write( SourceMesh mesh )
	{
		var (normals, coordinates) = (MeshExport.Stream( mesh, "normal", 3 ), MeshExport.Stream( mesh, "texcoord", 2 ));
		var streams = new Kv3ArrayValue();
		if ( normals is not null ) streams.Add( Stream( "normal", "normal_3d", normals.Corners.Select( x => Vector( normals.Values.AsSpan( x * 3, 3 ) ) ) ) );
		if ( coordinates is not null ) streams.Add( Stream( "texcoord", "texcoord_2d", coordinates.Corners.Select( x => Vector( coordinates.Values.AsSpan( x * 2, 2 ) ) ) ) );

		var faces = new Kv3ArrayValue();
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			faces.Add( new Kv3ObjectValue
			{
				{ "group_index", mesh.FaceMaterials[face] },
				{ "vertices", new Kv3ArrayValue( mesh.Corners.AsSpan( first, mesh.FaceSizes[face] ).ToArray().Select( x => (Kv3Value)x ) ) },
			} );
		}
		return new Kv3ObjectValue
		{
			{ "vertices_stream_data", Streams( mesh.Positions.Length, [Stream( "position", "position_3d", mesh.Positions.Select( x => Vector( [x.x, x.y, x.z] ) ) )] ) },
			{ "face_vertices_stream_data", Streams( mesh.Corners.Length, streams ) },
			{ "face_groups", new Kv3ArrayValue( mesh.Materials.Select( x => (Kv3Value)x.ToString() ) ) },
			{ "faces", faces },
		};
	}

	static Kv3ObjectValue Streams( int count, Kv3ArrayValue streams ) => new() { { "num_values", count }, { "streams", streams } };

	static Kv3ObjectValue Stream( string name, string type, IEnumerable<Kv3Value> values ) => new() { { "name", name }, { "type", type }, { "values", new Kv3ArrayValue( values ) } };

	static Kv3Value Vector( ReadOnlySpan<float> numbers )
	{
		var array = new Kv3ArrayValue();
		foreach ( var number in numbers ) array.Add( number );
		return array;
	}
}
