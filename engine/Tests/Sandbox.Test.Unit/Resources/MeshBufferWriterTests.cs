using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using Sandbox.Resources;
using System;

namespace ResourceTests;

[TestClass]
public class MeshBufferWriterTests
{
	[TestMethod]
	public void LargeMeshAllocatesOnlyOnePayload()
	{
		var vertices = new byte[1024 * 1024];
		vertices[^1] = 42;
		var mesh = new MeshBuffers { Vertices = VertexBufferHandle.Create( [], 16, vertices ) };
		var writer = new ResourceWriter();

		var before = GC.GetAllocatedBytesForCurrentThread();
		VmdlWriter.RegisterMeshBuffers( writer, mesh );
		var file = writer.ToArray();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.IsTrue( allocated < vertices.Length + 64 * 1024, $"Allocated {allocated} bytes for a 1 MiB mesh" );
		Assert.IsTrue( ResourceFile.Read( file ).Block( "MBUF" ).EndsWith( vertices ) );
	}

	[TestMethod]
	public void MultipleStreamsKeepTheirAlignmentAndOriginalBuffers()
	{
		var mesh = new MeshBuffers
		{
			Vertices = VertexBufferHandle.Create( [], 1, [1, 2, 3] ),
			AdditionalStreams = [VertexBufferHandle.Create( [], 1, [4, 5, 6] )],
			Indices = new IndexBufferHandle( 3, new int[] { 2, 0, 1 }.AsSpan() )
		};

		var writer = new ResourceWriter();
		writer.SetDataBlock( [7] );
		VmdlWriter.RegisterMeshBuffers( writer, mesh );
		writer.SetStreamingData( [8, 9] );
		mesh.Vertices = default;
		mesh.AdditionalStreams.Clear();
		mesh.Indices = default;

		var file = ResourceFile.Read( writer.ToArray() );
		Assert.IsTrue( file.Block( "DATA" ).SequenceEqual( new byte[] { 7 } ) );
		Assert.IsTrue( file.Data.AsSpan( file.HeaderSize ).SequenceEqual( new byte[] { 8, 9 } ) );

		var saved = ModelMesh.Read( new(), file.Block( "MBUF" ), "test", 0, 1, 1, false, null, mergeStreams: false );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, saved.VertexBuffers[0].Data );
		CollectionAssert.AreEqual( new byte[] { 4, 5, 6 }, saved.VertexBuffers[1].Data );
		Assert.AreEqual( 2u, saved.IndexBuffers[0][0] );
	}
}
