using Borealis.Backend;
using Borealis.Backend.Meshlets;
using Borealis.Source2.Models;
using Borealis.Vulkan;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using VertexField = Borealis.Source2.Models.VertexField;

namespace BorealisVulkanTests;

/// <summary>Draws of one prop in several places, its vertices stored once and each copy's lightmap coordinates beside them (<see cref="SharedVertices"/>).</summary>
[TestClass]
public class SharedVerticesTests : GpuTest
{
	const int PropVertices = 5, OtherVertices = 4;

	static readonly VertexField Position = new( "POSITION", 0, ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
	static readonly VertexField Normal = new( "NORMAL", 0, ColorFormat.R10G10B10A2_UNORM, 12, 0, false, 0 );
	static readonly VertexField Lightmap = new( "TEXCOORD", 3, ColorFormat.R32G32_FLOAT, 0, 1, false, 0 );

	/// <summary>What a stream takes of a page.</summary>
	static int Aligned( int bytes ) => (bytes + 15) & ~15;

	static byte[] Bytes( int count, int seed ) => Enumerable.Range( 0, count ).Select( x => (byte)(x * 7 + seed) ).ToArray();

	/// <summary>Three copies of a prop, and something else in the same buffers between the second and the third.</summary>
	static ModelMesh Mesh( bool lightmapped )
	{
		var vertices = new MeshVertexBuffer( PropVertices + OtherVertices, 16, [Position, Normal], Bytes( (PropVertices + OtherVertices) * 16, 1 ) );
		var uvs = new MeshVertexBuffer( PropVertices * 3 + OtherVertices, 8, [Lightmap], Bytes( (PropVertices * 3 + OtherVertices) * 8, 3 ) );
		var indices = new MeshIndexBuffer( 12, 4, MemoryMarshal.AsBytes( new uint[] { 0, 1, 2, 2, 3, 4, 0, 1, 2, 1, 2, 3 }.AsSpan() ).ToArray() );

		MeshDrawCall Draw( int id, int vertex, int uv, int start ) => new()
		{
			MeshId = id,
			Material = "a.vmat",
			VertexBuffers = lightmapped ? [(0, vertex * 16), (1, uv * 8)] : [(0, vertex * 16)],
			IndexBuffer = (0, 0),
			StartIndex = start,
			IndexCount = 6,
			VertexCount = PropVertices + OtherVertices,
		};

		List<MeshDrawCall> draws =
		[
			Draw( 0, 0, 0, 0 ), Draw( 1, 0, PropVertices, 0 ), Draw( 2, PropVertices, PropVertices * 2, 6 ), Draw( 3, 0, PropVertices * 2 + OtherVertices, 0 ),
		];

		var buffers = ModelMesh.ShareDrawStreams( draws, lightmapped ? [vertices, uvs] : [vertices], [indices] );
		return new ModelMesh { Name = "props", MeshGroupMask = 1, LodMask = 1, Bones = [], VertexBuffers = buffers, IndexBuffers = [indices], DrawCalls = draws };
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void CopiesAreNumberedApartAndReadTheirOwnVertices( bool lightmapped )
	{
		var mesh = Mesh( lightmapped );
		var stored = lightmapped ? 2 : 1;
		Assert.AreEqual( stored + 1, mesh.VertexBuffers.Count, "one buffer stands for every draw's vertices" );
		CollectionAssert.AreEqual( new[] { 0, 5, 10, 14 }, mesh.DrawCalls.Select( x => x.BaseVertex ).ToArray() );
		foreach ( var draw in mesh.DrawCalls ) Assert.AreEqual( (stored, 0), draw.VertexBuffers.Single() );

		var whole = mesh.VertexBuffers[stored];
		Assert.AreEqual( PropVertices * 3 + OtherVertices, whole.Count );
		Assert.AreEqual( lightmapped ? 24 : 16, whole.Stride );
		var data = whole.Data;
		var vertices = mesh.VertexBuffers[0].Data;
		Assert.IsTrue( data.AsSpan( 14 * whole.Stride, 16 ).SequenceEqual( vertices.AsSpan( 0, 16 ) ), "the third copy's first vertex is the prop's" );
		Assert.IsTrue( data.AsSpan( 10 * whole.Stride, 16 ).SequenceEqual( vertices.AsSpan( PropVertices * 16, 16 ) ), "the other draw keeps its own" );
		if ( lightmapped ) Assert.IsTrue( data.AsSpan( 15 * whole.Stride + 16, 8 ).SequenceEqual( mesh.VertexBuffers[1].Data.AsSpan( 15 * 8, 8 ) ), "with its own lightmap coordinates" );

		Assert.AreEqual( 3, whole.Shared.Stored( 17 ).Vertex, "a copy's vertex is where the prop is stored" );
		Assert.AreEqual( PropVertices, whole.Shared.Stored( 10 ).Vertex );
	}

	[TestMethod]
	public void DrawsThatShareNothingKeepTheirBuffers()
	{
		var vertices = new MeshVertexBuffer( 6, 16, [Position, Normal], new byte[96] );
		List<MeshDrawCall> draws =
		[
			new() { Material = "a.vmat", VertexBuffers = [(0, 0)], IndexCount = 3, VertexCount = 6 },
			new() { Material = "b.vmat", VertexBuffers = [(0, 0)], IndexCount = 3, VertexCount = 6 },
			new() { Material = "a.vmat", VertexBuffers = [(0, 0)], StartIndex = 3, IndexCount = 3, VertexCount = 6 },
		];
		MeshVertexBuffer[] buffers = [vertices];
		Assert.AreSame( buffers, ModelMesh.ShareDrawStreams( draws, buffers, [new MeshIndexBuffer( 6, 4, new byte[24] )] ) );
		Assert.AreEqual( 0, draws[2].BaseVertex );
	}

	/// <summary>
	/// The pages hold the prop once. Each copy's record reads its own vertices' bytes there with the shader's 32-bit sum, and
	/// every copy has the same meshlet and LOD range. A draw that binds a buffer gets one with every copy written out.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void TheRendererStoresAPropOnce( bool lightmapped )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.AddVertexStream( new byte[48] );
		var before = tables.Census().LiveBytes;
		var mesh = Mesh( lightmapped );
		var model = BackendModel.GeometryOf( backend, ModelFile.OfMeshes( [mesh] ) );
		try
		{
			var geometry = (IBackendGeometry)model;
			var stored = mesh.VertexBuffers.Where( x => x.Shared is null ).Sum( x => Aligned( x.Count * x.Stride ) );
			Assert.AreEqual( before + stored + Aligned( 12 * sizeof( ushort ) ), tables.Census().LiveBytes, "the stored vertices and 16-bit indices, no copies" );

			var pooled = geometry.For( 0, 0 ).Pooled.Value;
			var whole = mesh.VertexBuffers[^1];
			Assert.AreEqual( whole.Count, pooled.VertexCount, "every copy has visibility bits of its own" );

			var shared = whole.Shared;
			var fields = lightmapped ? 3 : 2;
			var starts = new uint[2];
			for ( int d = 0; d < mesh.DrawCalls.Count; d++ )
			{
				var first = mesh.DrawCalls[d].BaseVertex;
				var record = new byte[32 + fields * GeometryStream.Size];
				tables.ReadGeometry( pooled.RecordAt( first ), record );
				var streams = MemoryMarshal.Cast<byte, GeometryStream>( record.AsSpan( 32 ) );
				for ( int s = 0; s < mesh.VertexBuffers.Count - 1; s++ )
				{
					var stream = streams[s == 0 ? 0 : 2];
					var stride = stream.Format >> 16;
					Assert.AreEqual( (uint)mesh.VertexBuffers[s].Stride, stride );
					var at = unchecked(stream.Offset + (uint)first * stride) - (uint)shared.Copies[d].Offsets[s];
					if ( d == 0 ) starts[s] = at;
					Assert.AreEqual( starts[s], at, $"draw {d}'s stream {s}" );
					Assert.AreEqual( (uint)(first + shared.Copies[d].Count), stream.Count >> 1 );
				}
			}

			Assert.AreEqual( pooled.Range( 0, 6, 0 ), pooled.Range( 0, 6, 5 ) );
			Assert.AreEqual( pooled.Range( 0, 6, 0 ), pooled.Range( 0, 6, 14 ) );
			Assert.AreNotEqual( pooled.Range( 0, 6, 0 ), pooled.Range( 0, 6, 10 ) );

			var source = MeshletStore.SourceOf( model, 0, 0, pooled.IndexPage, pooled.IndexFormat ).At( 0, 14 );
			Assert.AreSame( mesh.VertexBuffers[0], source.Vertices, "meshlets are built from the stored vertices" );
			Assert.AreEqual( 0, source.VertexBase );

			Assert.IsFalse( geometry.For( 0, 3 ).Vertices.IsValid );
			var bound = geometry.Bound( 0, 3 );
			Assert.AreEqual( (long)whole.Count * whole.Stride, Device.SizeOf( bound.Vertices ) );
			Assert.AreEqual( bound.Vertices, geometry.Bound( 0, 0 ).Vertices, "one for all of them" );
			Assert.AreEqual( whole.Stride, bound.Layout.Stride );
			Assert.AreEqual( 14, bound.BaseVertex );
		}
		finally
		{
			Device.WaitIdle();
			model.Free();
		}

		Assert.AreEqual( before, tables.Census().LiveBytes );
	}
}
