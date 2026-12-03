using Borealis.Source2.Compression;
using System;
using System.IO;
using System.Security.Cryptography;

namespace BorealisTests;

/// <summary>
/// Compiled models' meshopt-encoded vertex and index buffers decoded by the engine's meshopt library
/// (<see cref="Meshopt"/>): buffers taken from real compiled models decode to the bytes they held.
/// </summary>
[TestClass]
public unsafe class MeshoptTests
{
	static void NeedLibrary()
	{
		if ( !MeshoptLibrary.Available ) Assert.Inconclusive( "The engine's meshopt library isn't built" );
	}

	/// <summary>Flatgrass, <c>node000_lr0_b119_s_cb_mesh_nocollapse5</c>: 4 vertices of 28 bytes, vertex codec version 1.</summary>
	[TestMethod]
	public void VertexBufferVersion1DecodesToItsBytes()
	{
		NeedLibrary();
		var source = Convert.FromHexString( "A1BABAAAFAFAAAFF00BB00BC0000780000780077000100020000EF000000030000D800D7000200010000D8000000020000009AC20000C2C200007EC20000B4BE000078BEFFFF0FE086837EA100000000000000" );
		var expected = Convert.FromHexString( "00009AC20000C2C200007EC20000B4BE000078BEFFFF0FE086837EA100003CC20000C2C200007EC20000F0BD000078BEFFFF0FE0F2847EA100003CC20000FEC200007EC20000F0BD000000BCFFFF0FE0F284EAA200009AC20000FEC200007EC20000B4BE000000BCFFFF0FE08683EAA2" );
		CollectionAssert.AreEqual( expected, Meshopt.DecodeVertexBuffer( source, 4, 28 ) );
	}

	/// <summary>Flatgrass, a mesh's 96 sequential indices (two bytes each), index codec version 0.</summary>
	[TestMethod]
	public void IndexBufferVersion0DecodesToItsBytes()
	{
		NeedLibrary();
		var source = Convert.FromHexString( "E0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0007687566778A9866589689801690000" );
		var expected = Enumerable.Range( 0, 96 ).SelectMany( i => new[] { (byte)i, (byte)0 } ).ToArray();
		CollectionAssert.AreEqual( expected, Meshopt.DecodeIndexBuffer( source, 96, 2 ) );
	}

	/// <summary>Construct, <c>28_darkroom_door_r_28_890</c>: 282 indices of two bytes, index codec version 1.</summary>
	[TestMethod]
	public void IndexBufferVersion1DecodesToItsBytes()
	{
		NeedLibrary();
		var source = Convert.FromHexString( "E1F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F000F0001000100010F000F000F000F000F0000010001000007687566778A9866589689801690000" );
		var decoded = Meshopt.DecodeIndexBuffer( source, 282, 2 );
		Assert.AreEqual( 564, decoded.Length );
		CollectionAssert.AreEqual( Convert.FromHexString( "000001000200000002000300040005000600040006000700" ), decoded[..24] );
		Assert.AreEqual( "4b10e74fe81c2df1f2a1819552d19a0ccfadb44fd2f3361336694743b004d6e7", Convert.ToHexStringLower( SHA256.HashData( decoded ) ) );
	}

	/// <summary>
	/// Vertex codec version 0, which a few compiled models still use: vertices encoded by the library at that version
	/// decode back to themselves.
	/// </summary>
	[TestMethod]
	public void VertexBufferVersion0RoundTrips()
	{
		NeedLibrary();
		var bound = (delegate* unmanaged< nuint, nuint, nuint >)MeshoptLibrary.Export( "meshopt_encodeVertexBufferBound" );
		var encode = (delegate* unmanaged< byte*, nuint, byte*, nuint, nuint, int, int, nuint >)MeshoptLibrary.Export( "meshopt_encodeVertexBufferLevel" );

		const int count = 300, stride = 32;
		var random = new System.Random( 7 );
		var vertices = new byte[count * stride];
		for ( int i = 0; i < vertices.Length; i++ ) vertices[i] = (byte)((i % stride < 12 ? i / stride : 0) + random.Next( 4 ));

		var encoded = new byte[(int)bound( count, stride )];
		nuint size;
		fixed ( byte* e = encoded )
		fixed ( byte* v = vertices )
			size = encode( e, (nuint)encoded.Length, v, count, stride, 2, 0 );

		Assert.AreEqual( 0xA0, encoded[0] );
		CollectionAssert.AreEqual( vertices, Meshopt.DecodeVertexBuffer( encoded.AsSpan( 0, (int)size ), count, stride ) );
	}

	[TestMethod]
	public void BadBuffersThrow()
	{
		NeedLibrary();
		var index = Convert.FromHexString( "E0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0F0007687566778A9866589689801690000" );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeIndexBuffer( index.AsSpan( 0, 40 ), 96, 2 ) );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeIndexBuffer( index, 95, 2 ) );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeIndexBuffer( index, 96, 3 ) );

		var future = (byte[])index.Clone();
		future[0] = 0xE9;
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeIndexBuffer( future, 96, 2 ) );

		var vertex = Convert.FromHexString( "A1BABAAAFAFAAAFF00BB00BC0000780000780077000100020000EF000000030000D800D7000200010000D8000000020000009AC20000C2C200007EC20000B4BE000078BEFFFF0FE086837EA100000000000000" );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeVertexBuffer( vertex.AsSpan( 0, 30 ), 4, 28 ) );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeVertexBuffer( vertex, 4, 30 ) );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeVertexBuffer( vertex, 4, 260 ) );
		Assert.ThrowsException<InvalidDataException>( () => Meshopt.DecodeVertexBuffer( index, 4, 28 ) );
	}
}
