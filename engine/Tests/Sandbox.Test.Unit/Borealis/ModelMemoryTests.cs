using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Borealis.Source2.Models;
using Borealis.Source2.Resources;

namespace BorealisTests;

[TestClass]
public class ModelMemoryTests
{
	[TestMethod]
	public void MeshReadersKeepDecodedDataThroughRelease()
	{
		var bytes = new byte[24];
		BinaryPrimitives.WriteSingleLittleEndian( bytes.AsSpan( 12 ), 42f );
		var vertices = Vertices with { Count = 2, Data = bytes, Again = () => throw new InvalidOperationException() };
		var indices = new MeshIndexBuffer( 2, 2, [0, 0, 1, 0] ) { Again = () => throw new InvalidOperationException() };
		var vertexReader = vertices.GetReader();
		var indexReader = indices.GetReader();
		vertices.Release();
		indices.Release();

		Assert.AreEqual( 1u, indexReader[1] );
		Assert.AreEqual( 42f, vertexReader.Read( vertices.Fields[0], (int)indexReader[1] ).X );
		Assert.AreEqual( 65537u, MeshIndexBuffer.Wide( [65537] ).GetReader()[0] );
		Assert.AreEqual( 65537u, new MeshIndexBuffer( 1, 4, [1, 0, 1, 0] ).GetReader()[0] );
	}

	static readonly MeshVertexBuffer Vertices = new( 8, 12, [new VertexField( "POSITION", 0, ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 )], new byte[96] );

	static byte[] CookedBlock()
	{
		const int rangesAt = CookedMeshlets.HeaderBytes, recordsAt = rangesAt + CookedMeshlets.RangeBytes;
		const int levelsAt = recordsAt + CookedMeshlets.RecordBytes, indicesAt = levelsAt + 2 * CookedMeshlets.LevelBytes;
		var block = new byte[indicesAt + 99 * 4];
		var span = block.AsSpan();
		BinaryPrimitives.WriteUInt32LittleEndian( span, CookedMeshlets.Magic );
		BinaryPrimitives.WriteUInt32LittleEndian( span[4..], 2 );
		BinaryPrimitives.WriteUInt16LittleEndian( span[8..], 64 );
		BinaryPrimitives.WriteUInt16LittleEndian( span[10..], 124 );
		BinaryPrimitives.WriteUInt32LittleEndian( span[12..], CookedMeshlets.IndicesInOrder | CookedMeshlets.HasLevels );
		BinaryPrimitives.WriteInt32LittleEndian( span[16..], 1 );
		BinaryPrimitives.WriteInt32LittleEndian( span[20..], rangesAt );
		BinaryPrimitives.WriteInt32LittleEndian( span[24..], 1 );
		BinaryPrimitives.WriteInt32LittleEndian( span[28..], recordsAt );
		BinaryPrimitives.WriteInt32LittleEndian( span[32..], 2 );
		BinaryPrimitives.WriteInt32LittleEndian( span[36..], levelsAt );
		BinaryPrimitives.WriteInt32LittleEndian( span[40..], 99 );
		BinaryPrimitives.WriteInt32LittleEndian( span[44..], indicesAt );

		// The range: index buffer 0, vertex buffer 0, indices [0, 6) at base vertex 0, record 0, both levels
		var range = span[rangesAt..];
		BinaryPrimitives.WriteInt32LittleEndian( range[12..], 6 );
		BinaryPrimitives.WriteInt32LittleEndian( range[24..], 1 );
		BinaryPrimitives.WriteUInt32LittleEndian( range[28..], CookedMeshlets.RangeLevels );
		BinaryPrimitives.WriteInt32LittleEndian( range[36..], 2 );

		// The levels: indices [0, 96) and [96, 99), no meshlets of their own
		BinaryPrimitives.WriteInt32LittleEndian( span[(levelsAt + 4)..], 96 );
		BinaryPrimitives.WriteInt32LittleEndian( span[(levelsAt + CookedMeshlets.LevelBytes)..], 96 );
		BinaryPrimitives.WriteInt32LittleEndian( span[(levelsAt + CookedMeshlets.LevelBytes + 4)..], 3 );
		for ( int i = 0; i < 99; i++ ) BinaryPrimitives.WriteUInt32LittleEndian( span[(indicesAt + i * 4)..], (uint)(i % 8) );
		return block;
	}

	static CookedLevels Levels( byte[] block, Func<ReadOnlyMemory<byte>> again, out MeshIndexBuffer indices )
	{
		indices = new MeshIndexBuffer( 6, 2, new byte[12] );
		var cooked = CookedMeshlets.Read( block, [Vertices], [indices], again );
		Assert.IsNotNull( cooked?[0], "the block reads" );
		indices = indices with { Meshlets = cooked[0] };
		return cooked[0].FindLevels( 0, 6, Vertices, 0 );
	}

	[TestMethod]
	public void CookedLevelsAreLetGoWithTheModelAndReadAgain()
	{
		var block = CookedBlock();
		var reads = 0;
		var levels = Levels( block, () => { reads++; return block; }, out var indices );
		var small = levels.Buffers[1].Data;
		var file = ModelFile.OfMeshes( [new ModelMesh { Name = "mesh", VertexBuffers = [Vertices], IndexBuffers = [indices], DrawCalls = [], Bones = [] }] );

		file.ReleaseBuffers();
		GC.Collect();
		var level = levels.Buffers[0];
		var decoded = level.Data;
		Assert.AreEqual( 96, level.Count );
		for ( int i = 0; i < level.Count; i++ ) Assert.AreEqual( (uint)(i % 8), level[i] );
		Assert.AreSame( decoded, levels.Buffers[0].Data );
		Assert.AreSame( small, levels.Buffers[1].Data );
		Assert.AreEqual( 1, reads );

		var kept = Levels( block, null, out var resident );
		var held = kept.Buffers[0].Data;
		resident.Meshlets.Release();
		Assert.AreSame( held, kept.Buffers[0].Data, "levels whose block can't be read again are kept" );
	}

	[TestMethod]
	public void CookedLevelsOfARebuiltFileThrow()
	{
		var block = CookedBlock();
		var rebuilt = false;
		var levels = Levels( block, () => rebuilt ? new byte[block.Length + 16] : block, out var indices );

		indices.Meshlets.Release();
		GC.Collect();
		rebuilt = true;
		Assert.ThrowsException<InvalidDataException>( () => levels.Buffers[0].Data );
	}

	[TestMethod]
	public void ReleasedVertexBuffersDecodeTheSameBytes()
	{
		// VBIB with one POSITION stream and no index buffers.
		const int stride = 12, fields = 40, data = fields + 56;
		var block = new byte[data + 32 * stride];
		int[] header = [16, 1, 0, 0, 32, stride, fields - 24, 1, data - 32, block.Length - data];
		for ( int i = 0; i < header.Length; i++ ) BinaryPrimitives.WriteInt32LittleEndian( block.AsSpan( i * 4 ), header[i] );
		"POSITION"u8.CopyTo( block.AsSpan( fields ) );
		BinaryPrimitives.WriteUInt32LittleEndian( block.AsSpan( fields + 36 ), (uint)ColorFormat.R32G32B32_FLOAT );
		new Random( 1 ).NextBytes( block.AsSpan( data ) );

		var reads = 0;
		var mesh = ModelMesh.Read( new Dictionary<string, object>(), block, "mesh", 0, ulong.MaxValue, 0xFF, false, null, againBuffers: () => { reads++; return block; } );
		var vertices = mesh.VertexBuffers.Single();
		Assert.AreEqual( "POSITION", vertices.Fields.Single().Semantic );
		vertices.Release();
		GC.Collect();
		CollectionAssert.AreEqual( block[data..], vertices.Data );
		Assert.AreEqual( 1, reads );
	}

	[TestMethod]
	public void BlocksReadAgainAreWhereTheResourceHasThem()
	{
		var bytes = ResourceFixture.Build( 0, ("DATA", new byte[8]), ("MBUF", new byte[16]), ("MBUF", new byte[4]) );
		var resource = ResourceFile.Read( bytes );
		for ( int i = 0; i < resource.Entries.Count; i++ )
		{
			var (type, offset, size) = resource.Entries[i];
			Assert.AreEqual( (offset, size), ModelFile.BlockAt( bytes, i, type, "mesh" ) );
		}

		Assert.AreEqual( resource.Find( "MBUF" ), ModelFile.FindBlock( bytes, "MBUF" ), "the first of a type" );
		Assert.IsNull( ModelFile.FindBlock( bytes, "MSHL" ) );
		Assert.ThrowsException<InvalidDataException>( () => ModelFile.BlockAt( bytes, 0, "MBUF", "mesh" ), "another type" );
		Assert.ThrowsException<InvalidDataException>( () => ModelFile.BlockAt( bytes, 3, "MBUF", "mesh" ), "past the table" );

		var corrupt = (byte[])bytes.Clone();
		BinaryPrimitives.WriteInt32LittleEndian( corrupt.AsSpan( 16 + 12 + 8 ), 1 << 20 );
		Assert.ThrowsException<InvalidDataException>( () => ModelFile.BlockAt( corrupt, 1, "MBUF", "mesh" ), "running off the end" );
		Assert.ThrowsException<InvalidDataException>( () => ModelFile.FindBlock( corrupt, "MBUF" ) );
	}
}
