using Borealis.Backend;
using Borealis.Backend.Meshlets;
using Borealis.Source2.Models;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

[TestClass]
public class ModelIndexUploadTests : GpuTest
{
	/// <summary>The last index decides whether all 24 indices fit. The draw also adds a nonzero base vertex.</summary>
	[TestMethod]
	[DataRow( 65535, IndexFormat.UInt16, 2 )]
	[DataRow( 65536, IndexFormat.UInt32, 4 )]
	public void IndexWidthFollowsStoredValuesAndPreservesDrawOffsets( int last, IndexFormat format, int size )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var (_, slot, _) = tables.AddIndices( new byte[16], format );
		var before = tables.Census().LiveBytes;
		var values = new uint[24];
		values[^1] = (uint)last;
		var source = new MeshIndexBuffer( values.Length, 4, MemoryMarshal.AsBytes( values.AsSpan() ).ToArray() );
		var position = new Borealis.Source2.Models.VertexField( "POSITION", 0, ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
		const int vertices = 65536 + 32;
		var call = new MeshDrawCall { IndexBuffer = (0, 4), StartIndex = 2, IndexCount = 21, BaseVertex = 16, VertexBuffers = [(0, 0)], VertexCount = vertices - 16 };
		var mesh = new ModelMesh
		{
			Name = "index upload",
			MeshGroupMask = 1,
			LodMask = 1,
			Bones = [],
			VertexBuffers = [new MeshVertexBuffer( vertices, 12, [position], new byte[vertices * 12] )],
			IndexBuffers = [source],
			DrawCalls = [call],
		};

		var model = BackendModel.GeometryOf( backend, ModelFile.OfMeshes( [mesh] ) );
		try
		{
			var draw = ((IBackendGeometry)model).For( 0, 0 );
			Assert.AreEqual( format, draw.IndexFormat );
			Assert.AreEqual( 16L + size, draw.IndexOffset, "one source index past the start of the uploaded range" );
			Assert.AreEqual( 16, draw.BaseVertex );
			var pooled = draw.Pooled.Value;
			Assert.AreEqual( slot, pooled.IndexPageSlot );
			Assert.AreEqual( format, pooled.IndexFormat );
			Assert.AreEqual( draw.IndexOffset, pooled.FirstIndex * (long)size );
			Assert.AreEqual( before + vertices * 12 + values.Length * size, tables.Census().LiveBytes );

			var cpu = MeshletStore.SourceOf( model, 0, 0, pooled.IndexPage, pooled.IndexFormat );
			Assert.AreEqual( 1, cpu.IndexBase );
			Assert.AreEqual( 4, cpu.Indices.Size );
			Assert.AreEqual( (uint)last, cpu.Indices[cpu.IndexBase + call.StartIndex + call.IndexCount - 1] );
		}
		finally
		{
			Device.WaitIdle();
			model.Free();
		}

		Assert.AreEqual( before, tables.Census().LiveBytes, "release exactly the bytes uploaded" );
	}
}
