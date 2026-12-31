using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>Triangles of a mesh ready to draw, all with one material. Each array has something for every vertex.</summary>
public sealed class PreviewMesh
{
	public string Name { get; private init; }
	public Vector3[] Positions { get; private init; }
	public Vector3[] Normals { get; private init; }

	/// <summary>With the bitangent's sign.</summary>
	public Vector4[] Tangents { get; private init; }
	public Vector2[] TexCoords { get; private init; }
	public int[] Indices { get; private init; }

	/// <summary>Makes one of each mesh of a file that has any triangles, posed as the file is.</summary>
	public static List<PreviewMesh> Create( SourceScene scene )
	{
		var meshes = new PreviewMesh[scene.Meshes.Count];
		Parallel.For( 0, meshes.Length, i => meshes[i] = Create( scene, scene.Meshes[i] ) );
		return [.. meshes.Where( x => x is not null )];
	}

	static PreviewMesh Create( SourceScene scene, SourceMesh source )
	{
		var merged = MeshMerge.Merge( scene, [source], new(), _ => SourceMaterial.Error );
		var streams = new SourceMesh
		{
			Name = source.Name,
			Positions = merged.Positions,
			Corners = merged.Corners,
			FaceSizes = merged.FaceSizes,
			FaceMaterials = merged.FaceMaterials,
		};
		streams.Materials.AddRange( merged.Materials );
		streams.Streams.Add( MeshExport.Stream( merged, "normal", 3 ) ?? FlatNormals( merged ) );
		streams.Streams.Add( MeshExport.Stream( merged, "texcoord", 2 ) ?? new( "texcoord", 0, 2 ) { Values = new float[2], Corners = new int[merged.Corners.Length] } );
		if ( VertexMeshBuilder.Build( streams, null, null, _ => { } ).FirstOrDefault() is not { Indices.Length: > 0 } mesh ) return null;

		var (normals, tangents, coordinates) = (mesh.Find( "normal" ), mesh.Find( "tangent" ), mesh.Find( "texcoord" ));
		var vertices = Enumerable.Range( 0, mesh.VertexCount ).ToArray();
		return new()
		{
			Name = source.Name,
			Positions = mesh.Positions,
			Normals = Array.ConvertAll( vertices, normals.Vector3 ),
			Tangents = Array.ConvertAll( vertices, x => new Vector4( tangents.Vector3( x ), tangents.Values[x * 4 + 3] ) ),
			TexCoords = Array.ConvertAll( vertices, coordinates.Vector2 ),
			Indices = Array.ConvertAll( mesh.Indices, x => (int)x ),
		};
	}

	static SourceStream FlatNormals( SourceMesh mesh )
	{
		var values = new float[mesh.FaceSizes.Length * 3];
		var corners = new int[mesh.Corners.Length];
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			var normal = Vector3.Zero;
			var start = mesh.Positions[mesh.Corners[first]];
			for ( var i = 1; i + 1 < mesh.FaceSizes[face]; i++ ) normal += Vector3.Cross( mesh.Positions[mesh.Corners[first + i]] - start, mesh.Positions[mesh.Corners[first + i + 1]] - start );
			normal = normal.Normal;
			(values[face * 3], values[face * 3 + 1], values[face * 3 + 2]) = (normal.x, normal.y, normal.z);
			corners.AsSpan( first, mesh.FaceSizes[face] ).Fill( face );
		}
		return new( "normal", 0, 3 ) { Values = values, Corners = corners };
	}
}
