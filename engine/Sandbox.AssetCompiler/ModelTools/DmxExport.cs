using System.Runtime.InteropServices;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>Writes meshes as a DMX model, each on its own node.</summary>
static class DmxExport
{
	const int ModelVersion = 22;

	public static void Write( Stream stream, IReadOnlyList<SourceMesh> meshes )
	{
		var materials = new Dictionary<string, DmxElement>( StringComparer.OrdinalIgnoreCase );
		var model = new DmxElement( "DmeModel", "model" )
		{
			["transform"] = NoTransform(),
			["visible"] = true,
			["children"] = meshes.Select( x => Node( x, materials ) ).ToArray(),
			["jointList"] = Array.Empty<DmxElement>(),

			// Z is up, and of the two others the first is forward
			["axisSystem"] = new DmxElement( "DmeAxisSystem", "axisSystem" ) { ["upAxis"] = 3, ["forwardParity"] = 1, ["coordSys"] = 0 },
		};
		DmxBinaryWriter.Write( stream, new( "DmElement", "root" ) { ["model"] = model }, "model", ModelVersion );
	}

	static DmxElement NoTransform() => new( "DmeTransform", "transform" ) { ["position"] = Vector3.Zero, ["orientation"] = Rotation.Identity };

	static DmxElement Node( SourceMesh mesh, Dictionary<string, DmxElement> materials )
	{
		var data = VertexData( mesh );
		var shape = new DmxElement( "DmeMesh", mesh.Name )
		{
			["visible"] = true,
			["currentState"] = data,
			["baseStates"] = new[] { data },
			["deltaStates"] = Array.Empty<DmxElement>(),
			["faceSets"] = FaceSets( mesh, materials ),
		};
		return new( "DmeDag", mesh.Name ) { ["transform"] = NoTransform(), ["shape"] = shape, ["visible"] = true, ["children"] = Array.Empty<DmxElement>() };
	}

	/// <summary>Every corner is a vertex of its own, with an index into each kind of data.</summary>
	static DmxElement VertexData( SourceMesh mesh )
	{
		var format = new List<string>();
		var data = new DmxElement( "DmeVertexData", "bind" ) { ["jointCount"] = 0, ["flipVCoordinates"] = true };
		Add( "position$0", mesh.Positions, mesh.Corners );
		if ( MeshExport.Stream( mesh, "normal", 3 ) is { } normals ) Add( "normal$0", MemoryMarshal.Cast<float, Vector3>( normals.Values ).ToArray(), normals.Corners );
		for ( var i = 0; MeshExport.Stream( mesh, "texcoord", 2, i ) is { } coordinates; i++ )
		{
			// They go up from the bottom, as flipVCoordinates says
			var values = MemoryMarshal.Cast<float, Vector2>( coordinates.Values ).ToArray();
			Add( $"texcoord${i}", Array.ConvertAll( values, x => new Vector2( x.x, 1 - x.y ) ), coordinates.Corners );
		}
		for ( var i = 0; MeshExport.Stream( mesh, "color", 4, i ) is { } colors; i++ )
		{
			var values = MemoryMarshal.Cast<float, Vector4>( colors.Values ).ToArray();
			Add( $"color${i}", Array.ConvertAll( values, x => new Color( x.x, x.y, x.z, x.w ).ToColor32() ), colors.Corners );
		}
		data["vertexFormat"] = format.ToArray();
		return data;

		void Add( string name, Array values, int[] corners )
		{
			format.Add( name );
			data[name] = values;
			data[$"{name}Indices"] = corners;
		}
	}

	/// <summary>The faces of each material. Each face ends with -1.</summary>
	static DmxElement[] FaceSets( SourceMesh mesh, Dictionary<string, DmxElement> materials )
	{
		var faces = mesh.Materials.ConvertAll( _ => new List<int>() );
		for ( var (face, corner) = (0, 0); face < mesh.FaceSizes.Length; face++ )
		{
			var set = faces[mesh.FaceMaterials[face]];
			for ( var end = corner + mesh.FaceSizes[face]; corner < end; corner++ ) set.Add( corner );
			set.Add( -1 );
		}
		return [.. faces.Zip( mesh.Materials ).Where( x => x.First.Count > 0 ).Select( x => Set( x.First, x.Second.ToString() ) )];

		DmxElement Set( List<int> corners, string name )
		{
			if ( !materials.TryGetValue( name, out var material ) ) materials[name] = material = new( "DmeMaterial", name ) { ["mtlName"] = name };
			return new( "DmeFaceSet", name ) { ["faces"] = corners.ToArray(), ["material"] = material };
		}
	}
}
