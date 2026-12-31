using System.Text;
using Sandbox.AssetCompiler.ModelTools;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class MeshExportTest
{
	const string Red = "materials/red.vmat", Blue = "materials/blue.vmat";

	/// <summary>A pentagon and a triangle that share an edge, each with its own material.</summary>
	static SourceMesh House( string name, float x = 0 )
	{
		int[] each = [.. Enumerable.Range( 0, 8 )];
		var mesh = new SourceMesh
		{
			Name = name,
			Positions = [new( x, 0, 0 ), new( x, 10, 0 ), new( x, 10, 10 ), new( x, 5, 15.25f ), new( x, 0, 10 ), new( x + 4, 5, -3 )],
			Corners = [0, 1, 2, 3, 4, 1, 0, 5],
			FaceSizes = [5, 3],
			FaceMaterials = [1, 0],
		};
		mesh.Materials.Add( new() { Name = Red, Path = Red } );
		mesh.Materials.Add( new() { Name = Blue, Path = Blue } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [1, 0, 0, 0, 0, -1], Corners = [0, 0, 0, 0, 0, 1, 1, 1] } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [.. each.SelectMany( i => new[] { i / 8f, i * 0.25f } )], Corners = each } );
		mesh.Streams.Add( new( "color", 0, 4 ) { Type = SourceStreamType.Color, Values = [1, 1, 1, 1, 1, 0, 0.2f, 0.4f], Corners = [0, 0, 0, 0, 0, 1, 1, 0] } );
		return mesh;
	}

	static byte[] Export( string extension, params SourceMesh[] meshes )
	{
		using var stream = new MemoryStream();
		MeshExport.Write( stream, extension, meshes );
		return stream.ToArray();
	}

	static SourceScene RoundTrip( string extension, params SourceMesh[] meshes ) => SourceFile.Read( $"models/export{extension}", Export( extension, meshes ) );

	/// <summary>Everything a corner has, for each face, by its material: files can have faces in another order.</summary>
	static string[] Faces( SourceMesh mesh, bool colors )
	{
		var faces = new List<string>();
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			var text = new StringBuilder( $"{mesh.Materials[mesh.FaceMaterials[face]]}:" );
			for ( var corner = first; corner < first + mesh.FaceSizes[face]; corner++ )
			{
				var position = mesh.Positions[mesh.Corners[corner]];
				Append( text, Numbers( [position.x, position.y, position.z] ) );
				foreach ( var semantic in colors ? new[] { "normal", "texcoord", "color" } : ["normal", "texcoord"] )
				{
					var stream = mesh.FindStream( semantic );
					Assert.IsNotNull( stream, semantic );
					Append( text, Numbers( stream.Values.AsSpan( stream.Corners[corner] * stream.Components, stream.Components ).ToArray() ) );
				}
			}
			faces.Add( text.ToString() );
		}
		return [.. faces.Order( StringComparer.Ordinal )];

		static void Append( StringBuilder text, string value ) => text.Append( ' ' ).Append( value );

		static string Numbers( float[] values ) => string.Join( ",", values.Select( x => MathF.Round( x, 4 ) + 0f ) );
	}

	[TestMethod]
	[DataRow( ".fbx", true )]
	[DataRow( ".dmx", true )]
	[DataRow( ".obj", false )]
	public void WhatIsWrittenIsReadBack( string extension, bool colors )
	{
		SourceMesh[] meshes = [House( "First" ), House( "Second", 100 )];
		var scene = RoundTrip( extension, meshes );
		var expected = meshes.SelectMany( x => Faces( x, colors ) ).Order( StringComparer.Ordinal );
		Assert.AreEqual( string.Join( "\n", expected ), string.Join( "\n", Faces( ModelSource.Polygons( scene, x => x.ToString() ), colors ) ) );
		CollectionAssert.AreEqual( new[] { "First", "Second" }, scene.Meshes.Select( x => x.Name ).Distinct().ToArray() );
		Assert.AreEqual( 0, scene.Warnings.Count, string.Join( "\n", scene.Warnings ) );
		Assert.IsTrue( scene.Meshes.All( x => x.Skin is null ) );
	}

	[TestMethod]
	[DataRow( ".fbx" )]
	[DataRow( ".dmx" )]
	public void NamesAreKeptAsTheyAre( string extension ) =>
		Assert.AreEqual( "Größe 2 (copy)", RoundTrip( extension, House( "Größe 2 (copy)" ) ).Meshes[0].Name );

	[TestMethod]
	public void ObjNamesHaveNoSpaces() => Assert.AreEqual( "My_mesh", RoundTrip( ".obj", House( "My  mesh" ) ).Meshes[0].Name );

	[TestMethod]
	[DataRow( ".fbx" )]
	[DataRow( ".dmx" )]
	[DataRow( ".obj" )]
	public void MeshesNeedNothingButPolygons( string extension )
	{
		var mesh = House( "Plain" );
		mesh.Streams.Clear();
		var scene = RoundTrip( extension, mesh );
		Assert.AreEqual( 2, scene.Meshes.Sum( x => x.FaceSizes.Length ) );
		Assert.IsTrue( scene.Meshes.All( x => x.FindStream( "texcoord" ) is null ) );
	}

	/// <summary>Slots with the same material are one in an FBX, where a node only has each once.</summary>
	[TestMethod]
	public void SlotsCanShareAMaterial()
	{
		var mesh = House( "Shared" );
		mesh.Materials.Insert( 0, new() { Name = Blue, Path = Blue } );
		mesh.FaceMaterials = [2, 1];
		var read = RoundTrip( ".fbx", mesh ).Meshes[0];
		CollectionAssert.AreEqual( new[] { Blue, Red }, read.FaceMaterials.Select( x => read.Materials[x].Path ).ToArray() );
	}

	/// <summary>Large arrays are compressed, and vertices without faces are still there.</summary>
	[TestMethod]
	public void LargeMeshesAreKept()
	{
		var random = new Random( 5 );
		var mesh = new SourceMesh
		{
			Name = "Large",
			Positions = [.. Enumerable.Range( 0, 5000 ).Select( _ => new Vector3( random.NextSingle(), random.NextSingle(), random.NextSingle() ) * 100 )],
			Corners = [.. Enumerable.Range( 0, 4000 ).Select( x => x + 7 )],
			FaceSizes = [.. Enumerable.Repeat( 4, 1000 )],
			FaceMaterials = new int[1000],
		};
		mesh.Materials.Add( new() { Name = Red, Path = Red } );
		foreach ( var extension in new[] { ".fbx", ".dmx", ".obj" } )
		{
			var read = ModelSource.Polygons( RoundTrip( extension, mesh ), x => x.ToString() );
			Assert.AreEqual( mesh.Corners.Length, read.Corners.Length, extension );

			// Turning an OBJ's axes rounds a little
			var furthest = mesh.Corners.Zip( read.Corners ).Max( x => (mesh.Positions[x.First] - read.Positions[x.Second]).Length );
			Assert.IsTrue( furthest <= (extension == ".obj" ? 0.0001f : 0), $"{extension} is {furthest} out" );
		}
	}

	/// <summary>Autodesk's readers want all of this, though ours doesn't.</summary>
	[TestMethod]
	public void FbxFilesEndAsTheyShould()
	{
		var data = Export( ".fbx", House( "First" ) );
		Assert.AreEqual( 7500, BitConverter.ToInt32( data, 23 ) );
		CollectionAssert.AreEqual( new byte[] { 0xf8, 0x5a, 0x8c, 0x6a }, data[^16..^12] );
		Assert.AreEqual( 7500, BitConverter.ToInt32( data, data.Length - 16 - 120 - 4 ) );
		Assert.AreEqual( 0, (data.Length - 16 - 128) % 16 );
	}

	[TestMethod]
	public void AFileCanStartPartWayThroughAStream()
	{
		using var stream = new MemoryStream();
		stream.Write( new byte[5] );
		MeshExport.Write( stream, ".fbx", [House( "First" )] );
		CollectionAssert.AreEqual( Export( ".fbx", House( "First" ) ), stream.ToArray()[5..] );
	}

	[TestMethod]
	public void MeshesThatAreWrongAreRefused()
	{
		var mesh = House( "Wrong" );
		mesh.Corners[3] = 6;
		Assert.ThrowsException<ArgumentException>( () => Export( ".fbx", mesh ) );
		mesh = House( "Wrong" );
		mesh.FaceMaterials[0] = 2;
		Assert.ThrowsException<ArgumentException>( () => Export( ".obj", mesh ) );
		Assert.ThrowsException<ArgumentException>( () => Export( ".gltf", House( "First" ) ) );
	}

	[TestMethod]
	public void DmxFilesKeepEveryKindOfValue()
	{
		var child = new DmxElement( "Child", "child" ) { ["back"] = null };
		var root = new DmxElement( "Root", "root" )
		{
			["int"] = -5,
			["float"] = 0.5f,
			["bool"] = true,
			["string"] = "text",
			["color"] = new Color32( 1, 2, 3, 4 ),
			["vector4"] = new Vector4( 1, 2, 3, 4 ),
			["rotation"] = Rotation.FromYaw( 90 ),
			["strings"] = new[] { "a", "b" },
			["floats"] = new[] { 1f, 2f },
			["children"] = new[] { child, null, child },
		};
		child["parent"] = root;

		using var stream = new MemoryStream();
		DmxBinaryWriter.Write( stream, root, "test", 3 );
		var file = DmxFile.Read( stream.ToArray() );
		Assert.AreEqual( ("binary", 9, "test", 3), (file.Encoding, file.EncodingVersion, file.Format, file.FormatVersion) );
		foreach ( var name in new[] { "int", "float", "bool", "string", "color", "vector4", "rotation" } ) Assert.AreEqual( root[name], file.Root[name], name );
		CollectionAssert.AreEqual( new[] { "a", "b" }, file.Root.Array<string>( "strings" ) );
		CollectionAssert.AreEqual( new[] { 1f, 2f }, file.Root.Array<float>( "floats" ) );
		var children = file.Root.Array<DmxElement>( "children" );
		Assert.AreEqual( 3, children.Length );
		Assert.IsNull( children[1] );
		Assert.AreSame( children[0], children[2] );
		Assert.AreSame( file.Root, children[0].Element( "parent" ) );
	}
}
