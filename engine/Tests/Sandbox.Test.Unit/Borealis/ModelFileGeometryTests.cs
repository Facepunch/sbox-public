using System;
using Borealis.Content;
using Borealis.Source2.Models;

namespace BorealisTests;

/// <summary>
/// A file model's vertices and indices read from its compiled file, as <see cref="Model.GetVertices"/> and
/// <see cref="Model.GetIndices"/> return them (Source 2's empty render system has nothing to read back):
/// LOD 0's buffers in turn, decoded the way native reads its buffers back.
/// </summary>
[TestClass]
public class ModelFileGeometryTests
{
	[TestMethod]
	public void ReadsSignedNormalizedNormalAndTangent()
	{
		VertexField[] fields = [
			new( "NORMAL", 0, ColorFormat.R8G8B8A8_SNORM, 0, 0, false, 0 ),
			new( "TANGENT", 0, ColorFormat.R8G8B8A8_SNORM, 4, 0, false, 0 )
		];
		var vertices = new Vertex[1];
		ModelFileGeometry.Read( [0x80, 0x7f, 0, 0, 0x81, 0, 0x40, 0xff], 8, fields, vertices );
		Assert.AreEqual( new Vector3( -1, 1, 0 ), vertices[0].Normal );
		Assert.AreEqual( new Vector4( -1, 0, 64f / 127f, -1f / 127f ), vertices[0].Tangent );
	}

	[TestMethod]
	public void ReadbackRanksTextureCoordinatesAcrossVertexStreams()
	{
		static VertexBufferHandle Stream( int semantic, byte x ) => VertexBufferHandle.Create(
			[new VertexField( "TEXCOORD", semantic, ColorFormat.R16G16_UINT, 0, 0, false, 0 )], 4, [x, 0, 0, 0] );

		var buffers = new MeshBuffers { Vertices = Stream( 4, 40 ), AdditionalStreams = [Stream( 1, 10 ), Stream( 2, 20 )] };
		var vertices = new Vertex[1];
		Assert.IsTrue( buffers.ReadVertices( vertices ) );
		Assert.AreEqual( 10f, vertices[0].TexCoord0.x );
		Assert.AreEqual( 20f, vertices[0].TexCoord1.x );

		vertices[0] = default;
		Assert.IsTrue( buffers.ReadVertices( vertices, asDrawn: true ) );
		Assert.AreEqual( 0f, vertices[0].TexCoord0.x );
		Assert.AreEqual( 10f, vertices[0].TexCoord1.x );
	}

	[TestMethod]
	public void IntegerTexCoordsUseTheirDeclaredWidthAndSign()
	{
		byte[] pairs = [0xff, 0xff, 0xfe, 0xff, 0xfd, 0xff, 0xff, 0xff];
		foreach ( var (format, stride, x, y) in new[]
		{
			(ColorFormat.R16G16_SINT, 4, -1f, -2f),
			(ColorFormat.R16G16_UINT, 4, 65535f, 65534f),
			(ColorFormat.R32G32_SINT, 8, -65537f, -3f),
			(ColorFormat.R32G32_UINT, 8, (float)0xfffeffffu, (float)0xfffffffdu)
		} )
		{
			VertexField[] fields = [new( "TEXCOORD", 0, format, 0, 0, false, 0 )];
			var vertices = new Vertex[1];
			foreach ( var asDrawn in new[] { false, true } )
			{
				ModelFileGeometry.Read( pairs.AsSpan( 0, stride ), stride, fields, vertices, asDrawn: asDrawn );
				Assert.AreEqual( new Vector4( x, y, 0, 0 ), vertices[0].TexCoord0, format.ToString() );
			}
		}
	}

	[TestMethod]
	public void FileModelGeometryReadsAsNativeReadsItBack()
	{
		var content = ContentFiles.FindGame();
		if ( content.Find( "models/dev/box.vmdl" ) is null ) Assert.Inconclusive( "No compiled core content" );
		var file = ModelFile.Load( content, "models/dev/box.vmdl" );

		var vertices = ModelFileGeometry.Vertices( file );
		var indices = ModelFileGeometry.Indices( file );
		var lod0 = file.Meshes.Where( m => (m.LodMask & 1) != 0 ).ToArray();
		Assert.AreEqual( lod0.Sum( m => m.VertexBuffers.Sum( b => b.Count ) ), vertices.Length );
		Assert.AreEqual( lod0.Sum( m => m.IndexBuffers.Sum( b => b.Count ) ), indices.Length );
		Assert.IsTrue( indices.All( i => i < vertices.Length ) );

		// Every triangle's corners are the file's positions, inside its bounds, with unit normals
		var mins = file.Mins - new System.Numerics.Vector3( 0.01f );
		var maxs = file.Maxs + new System.Numerics.Vector3( 0.01f );
		foreach ( var v in vertices )
		{
			Assert.IsTrue( v.Position.x >= mins.X && v.Position.y >= mins.Y && v.Position.z >= mins.Z && v.Position.x <= maxs.X && v.Position.y <= maxs.Y && v.Position.z <= maxs.Z, $"{v.Position} outside {file.Mins} {file.Maxs}" );
			Assert.AreEqual( 1f, v.Normal.Length, 0.02f );
		}

		var first = lod0[0].VertexBuffers[0];
		var position = first.Find( "POSITION" ).Value;
		var expected = first.Read( position, 1 );
		Assert.AreEqual( expected.X, vertices[1].Position.x, 1e-5f );
		Assert.AreEqual( expected.Z, vertices[1].Position.z, 1e-5f );
		Assert.AreEqual( lod0[0].IndexBuffers[0][2], indices[2] );
	}

	[TestMethod]
	public void FileGeometrySharesASnapshotUntilCollected()
	{
		var content = ContentFiles.FindGame();
		const string path = "models/dev/box.vmdl";
		if ( content.Find( path ) is null ) Assert.Inconclusive( "No compiled core content" );
		var source = new FileGeometrySource();
		var reference = ReadTwice( source, content, path );
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.IsFalse( reference.IsAlive, "a live model should not pin the decoded buffers" );
		Assert.IsNotNull( source.Read( content, path ) );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference ReadTwice( FileGeometrySource source, ContentFiles content, string path )
	{
		var first = source.Read( content, path );
		Assert.IsNotNull( first );
		Assert.AreSame( first, source.Read( content, path ) );
		return new WeakReference( first );
	}
}
