using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>
/// Writes meshes as an FBX file, each on its own node. Materials are named after their paths, which they also have as a
/// "vmatPath" property, as 3D programs rename things.
/// </summary>
static class FbxExport
{
	const double CentimetersPerInch = 2.54;
	const long DocumentId = 1;

	public static void Write( Stream stream, IReadOnlyList<SourceMesh> meshes )
	{
		// Zero is the scene, and everything else has a number of its own
		var materials = meshes.SelectMany( x => x.Materials ).Select( x => x.ToString() ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		var materialIds = materials.Index().ToDictionary( x => x.Item, x => DocumentId + 1 + x.Index, StringComparer.OrdinalIgnoreCase );
		var firstMesh = DocumentId + 1 + materials.Length;

		using var writer = new FbxWriter( stream );
		WriteHeader( writer );
		WriteSettings( writer );
		WriteDefinitions( writer, meshes.Count, materials.Length );

		writer.Open( "Objects" );
		for ( var i = 0; i < meshes.Count; i++ )
		{
			WriteGeometry( writer, GeometryId( i ), meshes[i] );
			WriteModel( writer, ModelId( i ), meshes[i].Name );
		}
		foreach ( var material in materials ) WriteMaterial( writer, materialIds[material], material );
		writer.Close();

		writer.Open( "Connections" );
		for ( var i = 0; i < meshes.Count; i++ )
		{
			writer.Write( "C", "OO", ModelId( i ), 0L );
			writer.Write( "C", "OO", GeometryId( i ), ModelId( i ) );

			// Faces have their material by the order these are in
			foreach ( var material in SlotsOf( meshes[i] ).Names ) writer.Write( "C", "OO", materialIds[material], ModelId( i ) );
		}
		writer.Close();

		writer.Open( "Takes" );
		writer.Write( "Current", "" );
		writer.Close();

		long GeometryId( int mesh ) => firstMesh + mesh * 2;

		long ModelId( int mesh ) => firstMesh + mesh * 2 + 1;
	}

	/// <summary>A node can't have a material twice, so slots with the same one are one.</summary>
	static (List<string> Names, int[] Slots) SlotsOf( SourceMesh mesh )
	{
		var names = new List<string>();
		var slots = mesh.Materials.Select( x =>
		{
			var slot = names.FindIndex( name => string.Equals( name, x.ToString(), StringComparison.OrdinalIgnoreCase ) );
			if ( slot >= 0 ) return slot;
			names.Add( x.ToString() );
			return names.Count - 1;
		} ).ToArray();
		return (names, slots);
	}

	static void WriteHeader( FbxWriter writer )
	{
		const string creator = "s&box";
		writer.Open( "FBXHeaderExtension" );
		writer.Write( "FBXHeaderVersion", 1003 );
		writer.Write( "FBXVersion", FbxWriter.Version );
		writer.Write( "EncryptionType", 0 );
		writer.Write( "Creator", creator );
		writer.Close();

		writer.Write( "FileId", FbxWriter.FileId );
		writer.Write( "CreationTime", FbxWriter.CreationTime );
		writer.Write( "Creator", creator );
	}

	static void WriteSettings( FbxWriter writer )
	{
		writer.Open( "GlobalSettings" );
		writer.Write( "Version", 1000 );
		writer.Open( "Properties70" );
		foreach ( var (name, axis) in new[] { ("UpAxis", 2), ("FrontAxis", 0), ("CoordAxis", 1) } )
		{
			writer.Property( name, ("int", "Integer"), "", axis );
			writer.Property( $"{name}Sign", ("int", "Integer"), "", 1 );
		}
		writer.Property( "OriginalUpAxis", ("int", "Integer"), "", 2 );
		writer.Property( "OriginalUpAxisSign", ("int", "Integer"), "", 1 );
		writer.Property( "UnitScaleFactor", ("double", "Number"), "", CentimetersPerInch );
		writer.Property( "OriginalUnitScaleFactor", ("double", "Number"), "", CentimetersPerInch );
		writer.Close();
		writer.Close();

		writer.Open( "Documents" );
		writer.Write( "Count", 1 );
		writer.Open( "Document", DocumentId, "", "Scene" );
		writer.Open( "Properties70" );
		writer.Property( "SourceObject", ("object", ""), "" );
		writer.Property( "ActiveAnimStackName", ("KString", ""), "", "" );
		writer.Close();
		writer.Write( "RootNode", 0L );
		writer.Close();
		writer.Close();

		writer.Open( "References" );
		writer.Close();
	}

	static void WriteDefinitions( FbxWriter writer, int meshes, int materials )
	{
		writer.Open( "Definitions" );
		writer.Write( "Version", 100 );
		writer.Write( "Count", 1 + meshes * 2 + materials );
		foreach ( var (type, count) in new[] { ("GlobalSettings", 1), ("Geometry", meshes), ("Model", meshes), ("Material", materials) } )
		{
			writer.Open( "ObjectType", type );
			writer.Write( "Count", count );
			writer.Close();
		}
		writer.Close();
	}

	/// <summary>Names are followed by what they're of.</summary>
	static string Named( string name, string type ) => $"{name}\0\x01{type}";

	static void WriteModel( FbxWriter writer, long id, string name )
	{
		writer.Open( "Model", id, Named( name, "Model" ), "Mesh" );
		writer.Write( "Version", 232 );
		writer.Open( "Properties70" );
		writer.Property( "DefaultAttributeIndex", ("int", "Integer"), "", 0 );
		writer.Close();
		writer.Write( "Shading", 'T' );
		writer.Write( "Culling", "CullingOff" );
		writer.Close();
	}

	static void WriteMaterial( FbxWriter writer, long id, string name )
	{
		writer.Open( "Material", id, Named( name, "Material" ), "" );
		writer.Write( "Version", 102 );
		writer.Write( "ShadingModel", "lambert" );
		writer.Write( "MultiLayer", 0 );
		writer.Open( "Properties70" );
		writer.Property( "DiffuseColor", ("Color", ""), "A", 0.8, 0.8, 0.8 );
		writer.Property( "vmatPath", ("KString", ""), "U", name );
		writer.Close();
		writer.Close();
	}

	static void WriteGeometry( FbxWriter writer, long id, SourceMesh mesh )
	{
		var vertices = new double[mesh.Positions.Length * 3];
		for ( var i = 0; i < mesh.Positions.Length; i++ ) (vertices[i * 3], vertices[i * 3 + 1], vertices[i * 3 + 2]) = (mesh.Positions[i].x, mesh.Positions[i].y, mesh.Positions[i].z);

		// The last corner of each face is negative
		var corners = mesh.Corners.ToArray();
		for ( var (face, end) = (0, 0); face < mesh.FaceSizes.Length; face++ )
		{
			end += mesh.FaceSizes[face];
			if ( mesh.FaceSizes[face] > 0 ) corners[end - 1] = ~corners[end - 1];
		}

		writer.Open( "Geometry", id, Named( mesh.Name, "Geometry" ), "Mesh" );
		writer.Write( "GeometryVersion", 124 );
		writer.Write( "Vertices", vertices );
		writer.Write( "PolygonVertexIndex", corners );

		var layers = new List<List<string>> { new() };
		if ( MeshExport.Stream( mesh, "normal", 3 ) is { } normals )
		{
			// Few programs expect these to have indices
			var values = new double[normals.Corners.Length * 3];
			for ( var i = 0; i < values.Length; i++ ) values[i] = normals.Values[normals.Corners[i / 3] * 3 + i % 3];
			OpenLayer( "LayerElementNormal", 0, "", "ByPolygonVertex", "Direct" );
			writer.Write( "Normals", values );
			writer.Close();
		}
		for ( var i = 0; MeshExport.Stream( mesh, "color", 4, i ) is { } colors; i++ )
		{
			OpenLayer( "LayerElementColor", i, $"colorSet{i + 1}", "ByPolygonVertex", "IndexToDirect" );
			writer.Write( "Colors", Array.ConvertAll( colors.Values, x => (double)x ) );
			writer.Write( "ColorIndex", colors.Corners );
			writer.Close();
		}
		for ( var i = 0; MeshExport.Stream( mesh, "texcoord", 2, i ) is { } coordinates; i++ )
		{
			// They go up from the bottom here
			var values = Array.ConvertAll( coordinates.Values, x => (double)x );
			for ( var k = 1; k < values.Length; k += 2 ) values[k] = 1 - values[k];
			OpenLayer( "LayerElementUV", i, $"map{i + 1}", "ByPolygonVertex", "IndexToDirect" );
			writer.Write( "UV", values );
			writer.Write( "UVIndex", coordinates.Corners );
			writer.Close();
		}
		var slots = SlotsOf( mesh ).Slots;
		OpenLayer( "LayerElementMaterial", 0, "", "ByPolygon", "IndexToDirect" );
		writer.Write( "Materials", Array.ConvertAll( mesh.FaceMaterials, x => slots[x] ) );
		writer.Close();

		for ( var i = 0; i < layers.Count; i++ )
		{
			writer.Open( "Layer", i );
			writer.Write( "Version", 100 );
			foreach ( var type in layers[i] )
			{
				writer.Open( "LayerElement" );
				writer.Write( "Type", type );
				writer.Write( "TypedIndex", i );
				writer.Close();
			}
			writer.Close();
		}
		writer.Close();

		void OpenLayer( string type, int index, string name, string mapping, string reference )
		{
			while ( layers.Count <= index ) layers.Add( [] );
			layers[index].Add( type );
			writer.Open( type, index );
			writer.Write( "Version", 101 );
			writer.Write( "Name", name );
			writer.Write( "MappingInformationType", mapping );
			writer.Write( "ReferenceInformationType", reference );
		}
	}
}
