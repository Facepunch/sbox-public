using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Compression;
using Sandbox.Internal;
using Sandbox.Network;
using System.Text.Json.Nodes;

namespace NetworkTests;

// Decode uses a shared static buffer (single-threaded by design in production),
// so these tests must not run in parallel with each other.
[TestClass]
[DoNotParallelize]
public class ConnectionWireTest
{
	[TestMethod]
	public void UploadRateIsSharedByClients()
	{
		var system = new NetworkSystem( "upload-rate-test", new TypeLibrary() );
		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 128;
			Assert.AreEqual( 0.0, system.FileUploadDelay( 1, 128 * 1024 ) );
			Assert.AreEqual( 1.0, system.FileUploadDelay( 1, 64 * 1024 ) );
			Assert.AreEqual( 0.0, system.FileUploadDelay( 2, 64 * 1024 ) );
			Assert.AreEqual( 0.5, system.FileUploadDelay( 2, 64 * 1024 ) );
			NetworkSystem.FileUploadKiB = 0;
			Assert.AreEqual( 0.0, system.FileUploadDelay( 2, 1024 ) );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}

	[TestMethod]
	public async Task DelayedFileReplyDoesNotBlockMessagesOrSurviveANewHandshake()
	{
		var system = new NetworkSystem( "file-upload-test", new TypeLibrary() );
		var source = new StubConnection { System = system };
		var sent = 0;
		source.Sent = _ => sent++;
		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 128;
			var now = (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
			system.FileUploadDelay( now, 32 * 1024 );
			var ready = source.WaitForFileUpload( 1 );
			using ( var message = ByteStream.Create( 16 ) )
			{
				message.Write( 42 );
				source.SendStream( message );
			}
			Assert.AreEqual( 1, sent );
			source.HandshakeId = Guid.NewGuid();
			Assert.IsFalse( await ready.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
			Assert.AreEqual( 1, sent );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
		}
	}

	[TestMethod]
	public async Task LocalInstanceFileReplyIgnoresTheUploadRate()
	{
		// Arrange
		var system = new NetworkSystem( "local-upload-test", new TypeLibrary() );
		var remote = new StubConnection { System = system };
		using var socket = new System.Net.Sockets.TcpClient();
		var local = new TcpChannel( socket ) { System = system };
		var previous = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 1;
			var now = (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
			system.FileUploadDelay( now, 1024 * 1024 );

			// Act
			var paced = remote.WaitForFileUpload( 1 );
			var unpaced = local.WaitForFileUpload( 4 * 1024 * 1024 );

			// Assert
			Assert.IsTrue( unpaced.IsCompletedSuccessfully && unpaced.Result );
			Assert.IsFalse( paced.IsCompleted );
			remote.HandshakeId = Guid.NewGuid();
			Assert.IsFalse( await paced.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previous;
			local.Close( 0, "test" );
		}
	}

	[TestMethod]
	public async Task FileResponseRoundTripsThroughWorkerAndChunkReceiver()
	{
		var source = new StubConnection();
		var receiver = new StubConnection();
		var bytes = new byte[400 * 1024];
		new Random( 42 ).NextBytes( bytes );
		var id = Guid.NewGuid();
		byte[] received = null;
		source.Sent = packet => receiver.OnRawPacketReceived( packet, message => received = message.Data.ToArray() );
		await source.SendFileResponse( id, bytes ).WaitAsync( TimeSpan.FromSeconds( 5 ) );

		using var stream = ByteStream.CreateReader( received );
		Assert.AreEqual( InternalMessageType.Response, stream.Read<InternalMessageType>() );
		Assert.AreEqual( id, stream.Read<Guid>() );
		Assert.AreEqual( InternalMessageType.Packed, stream.Read<InternalMessageType>() );
		var library = new TypeLibrary();
		var reader = stream;
		CollectionAssert.AreEqual( bytes, library.FromBytes<byte[]>( ref reader ) );
	}

	[TestMethod]
	public void ConcurrentJoinsCanUseTheSameSceneBytes()
	{
		var data = Enumerable.Repeat( (byte)42, 256 * 1024 ).ToArray();
		var baseline = new SnapshotBaseline( new byte[32768] );
		var packets = Enumerable.Range( 0, 4 ).Select( _ => Task.Run( () => Connection.EncodeSnapshot( data, baseline, count: false ) ) ).ToArray();
		foreach ( var packet in Task.WhenAll( packets ).GetAwaiter().GetResult() )
		{
			Assert.AreEqual( Connection.FlagZstd, packet[0] );
			Assert.AreEqual( baseline.Hash, BinaryPrimitives.ReadUInt64LittleEndian( packet.AsSpan( 5 ) ) );
			Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( packet ) );
			Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( packet, new SnapshotBaseline( new byte[16384] ) ) );
			CollectionAssert.AreEqual( data, Connection.Decode( packet, baseline ).ToArray() );
		}
	}

	[TestMethod]
	public void SnapshotCompressionRequiresExactDecodedLength()
	{
		var data = Enumerable.Repeat( (byte)42, 256 * 1024 ).ToArray();
		var bytes = Connection.EncodeSnapshot( data );
		Assert.AreEqual( Connection.FlagZstd, bytes[0] );
		Assert.AreEqual( 0UL, BinaryPrimitives.ReadUInt64LittleEndian( bytes.AsSpan( 5 ) ) );
		Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( bytes.AsSpan( 0, 12 ) ) );
		CollectionAssert.AreEqual( data, Connection.Decode( bytes, new SnapshotBaseline( new byte[32768] ) ).ToArray() );
		CollectionAssert.AreEqual( data, Connection.Decode( bytes ).ToArray() );
		Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( bytes.AsSpan( 0, bytes.Length - 1 ) ) );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 1 ), data.Length - 1 );
		Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( bytes ) );
		BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( 1 ), data.Length + 1 );
		Assert.ThrowsException<InvalidDataException>( () => Connection.Decode( bytes ) );
	}

	[TestMethod]
	public void WorkerSnapshotRoundTripsThroughChunkReceiver()
	{
		var library = new TypeLibrary();
		library.AddAssembly( typeof( Scene ).Assembly, false );
		var capture = new SnapshotCapture();
		using ( var blobs = BlobDataSerializer.Capture() )
			capture.CaptureScene( "{}"u8.ToArray(), blobs );
		var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes( new JsonObject { ["Name"] = "Worker snapshot" } );
		var table = new byte[400 * 1024];
		new Random( 42 ).NextBytes( table );
		capture.Snapshot.NetworkObjects.Add( new ObjectCreateMsg { JsonData = json, TableData = table } );
		var serializer = library.CreateDetachedSerializer( typeof( InitialSnapshotResponse ), typeof( SnapshotMsg ),
			typeof( SnapshotMsg.GameObjectSystemData ), typeof( ObjectCreateMsg ) );
		var encoded = Task.Run( () => capture.Encode( serializer, s => new InitialSnapshotResponse { Snapshot = s }, NetFlags.Reliable ) ).GetAwaiter().GetResult();
		serializer.Dispose();
		Assert.IsTrue( encoded.Length > 2, "The worker retains the whole message and prepares its chunks" );
		var packets = encoded.Skip( 1 ).ToArray();
		byte[] received = null;
		var connection = new StubConnection();
		foreach ( var packet in packets )
		{
			connection.OnRawPacketReceived( packet, m => received = m.Data.ToArray() );
		}
		Assert.IsNotNull( received );
		var stream = ByteStream.Create( 1024 );
		try
		{
			stream.Write( InternalMessageType.Packed );
			library.ToBytes( new InitialSnapshotResponse { Snapshot = capture.Materialize() }, ref stream );
			CollectionAssert.AreEqual( stream.ToArray(), received );
		}
		finally
		{
			stream.Dispose();
		}
	}

	[TestMethod]
	public void ExactChunkSizeDoesNotProduceInvalidSingleChunk()
	{
		var encoded = new byte[Connection.MaxChunkSize];
		var packets = Connection.CreatePackets( encoded, NetFlags.Reliable );
		Assert.AreEqual( 1, packets.Length );
		CollectionAssert.AreEqual( encoded, packets[0] );
	}

	[TestMethod]
	public void RoundTrip_SmallPayload_UsesRawFlag()
	{
		using var stream = ByteStream.Create( 32 );
		stream.Write( 42 );
		stream.Write( "hello" );

		var encoded = Connection.EncodePacket( stream );

		Assert.AreEqual( Connection.FlagRaw, encoded.Span[0], "Small payload should use FlagRaw" );

		var decoded = Connection.Decode( encoded.Span );
		var original = stream.ToSpan();
		Assert.IsTrue( decoded.SequenceEqual( original ) );
	}

	[TestMethod]
	public void RoundTrip_LargePayload_Compresses()
	{
		// Build a payload large enough that LZ4 should actually compress it (repetitive data).
		using var stream = ByteStream.Create( 1024 );
		for ( int i = 0; i < 200; i++ )
			stream.Write( 0x41414141 );

		var encoded = Connection.EncodePacket( stream );

		Assert.AreEqual( Connection.FlagCompressed, encoded.Span[0], "Large repetitive payload should compress" );

		var decoded = Connection.Decode( encoded.Span );
		var original = stream.ToSpan();
		Assert.IsTrue( decoded.SequenceEqual( original ) );
	}

	[TestMethod]
	public void BuildChunkPacket_HeaderFormat()
	{
		var payload = new byte[] { 0xAA, 0xBB, 0xCC };
		var chunk = Connection.BuildChunkPacket( payload, chunkIndex: 2, totalChunks: 5 );

		Assert.AreEqual( Connection.FlagChunk, chunk[0] );
		Assert.AreEqual( 2u, BinaryPrimitives.ReadUInt32LittleEndian( chunk.AsSpan( 1 ) ) );
		Assert.AreEqual( 5u, BinaryPrimitives.ReadUInt32LittleEndian( chunk.AsSpan( 5 ) ) );
		Assert.IsTrue( chunk.AsSpan( 9 ).SequenceEqual( payload ) );
	}

	[TestMethod]
	public void Decode_EmptyPacket_ReturnsEmpty()
	{
		var result = Connection.Decode( ReadOnlySpan<byte>.Empty );
		Assert.AreEqual( 0, result.Length );
	}

	[TestMethod]
	public void Decode_UnknownFlag_Throws()
	{
		var packet = new byte[] { 0xFF, 0x01, 0x02 };
		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void Decode_CompressedTooShort_Throws()
	{
		// FlagCompressed but no origLen bytes
		var packet = new byte[] { Connection.FlagCompressed, 0x01 };
		Assert.ThrowsException<InvalidDataException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void Decode_CompressedNegativeOrigLen_Throws()
	{
		// FlagCompressed + origLen = -1
		var packet = new byte[1 + sizeof( int )];
		packet[0] = Connection.FlagCompressed;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 1 ), -1 );

		Assert.ThrowsException<InvalidDataException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void Decode_CompressedZeroOrigLen_Throws()
	{
		var packet = new byte[1 + sizeof( int )];
		packet[0] = Connection.FlagCompressed;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 1 ), 0 );

		Assert.ThrowsException<InvalidDataException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void Decode_CompressedHugeOrigLen_Throws()
	{
		// origLen = int.MaxValue — way above MaxDecompressedSize
		var packet = new byte[1 + sizeof( int ) + 4];
		packet[0] = Connection.FlagCompressed;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 1 ), int.MaxValue );

		Assert.ThrowsException<InvalidDataException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void Decode_CompressedSizeMismatch_Throws()
	{
		// Craft a valid compressed packet but tamper the origLen to be larger than actual data.
		var original = new byte[256];
		Random.Shared.NextBytes( original );
		var compressed = LZ4.CompressBlock( original );

		// Claim origLen is original.Length + 100 but LZ4 will only decompress original.Length bytes.
		var packet = new byte[1 + sizeof( int ) + compressed.Length];
		packet[0] = Connection.FlagCompressed;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 1 ), original.Length + 100 );
		compressed.CopyTo( packet.AsSpan( 1 + sizeof( int ) ) );

		Assert.ThrowsException<InvalidDataException>( () =>
		{
			Connection.Decode( packet );
		} );
	}

	[TestMethod]
	public void AssembleChunk_TooShort_IsDropped()
	{
		// FlagChunk header needs 9 bytes minimum
		var packet = new byte[] { Connection.FlagChunk, 0x00, 0x00, 0x00, 0x00 };

		var conn = new StubConnection();
		Assert.IsFalse( ReceiveIsDelivered( conn, packet ), "Malformed chunk packet should be dropped, not delivered" );
	}

	[TestMethod]
	public void AssembleChunk_IndexExceedsTotal_IsDropped()
	{
		// index=5, total=3 — invalid
		var packet = MakeChunkPacket( chunkIndex: 5, totalChunks: 3, dataLength: 10 );

		var conn = new StubConnection();
		Assert.IsFalse( ReceiveIsDelivered( conn, packet ), "Malformed chunk packet should be dropped, not delivered" );
	}

	[TestMethod]
	public void AssembleChunk_TotalOne_IsDropped()
	{
		// total=1 is invalid for chunked messages (should have been sent as a single packet)
		var packet = MakeChunkPacket( chunkIndex: 0, totalChunks: 1, dataLength: 10 );

		var conn = new StubConnection();
		Assert.IsFalse( ReceiveIsDelivered( conn, packet ), "Malformed chunk packet should be dropped, not delivered" );
	}

	[TestMethod]
	public void AssembleChunk_TotalExceedsLimit_IsDropped()
	{
		var packet = MakeChunkPacket( chunkIndex: 0, totalChunks: 2000, dataLength: 10 );

		var conn = new StubConnection();
		Assert.IsFalse( ReceiveIsDelivered( conn, packet ), "Malformed chunk packet should be dropped, not delivered" );
	}

	[TestMethod]
	public void AssembleChunk_OutOfOrderWithoutFirst_IsDropped()
	{
		// Send chunk index=1 without a preceding index=0 — no assembly in progress
		var packet = MakeChunkPacket( chunkIndex: 1, totalChunks: 3, dataLength: 10 );

		var conn = new StubConnection();
		Assert.IsFalse( ReceiveIsDelivered( conn, packet ), "Malformed chunk packet should be dropped, not delivered" );
	}

	// Helpers

	private static byte[] MakeChunkPacket( uint chunkIndex, uint totalChunks, int dataLength )
	{
		var result = new byte[9 + dataLength];
		result[0] = Connection.FlagChunk;
		BinaryPrimitives.WriteUInt32LittleEndian( result.AsSpan( 1 ), chunkIndex );
		BinaryPrimitives.WriteUInt32LittleEndian( result.AsSpan( 5 ), totalChunks );
		return result;
	}

	// Drives the receive path and reports whether the packet reached the handler. A malformed packet must be
	// dropped without throwing out of OnRawPacketReceived, so the call returning normally is part of the test.
	private static bool ReceiveIsDelivered( StubConnection conn, byte[] packet )
	{
		var delivered = false;
		conn.OnRawPacketReceived( packet, _ => delivered = true );
		return delivered;
	}

	/// <summary>
	/// Minimal concrete <see cref="Connection"/> for testing receive-side logic without a real transport.
	/// </summary>
	internal sealed class StubConnection : Connection
	{
		public override bool IsHost => false;
		internal Action<byte[]> Sent;
		internal override void InternalSend( NetPacket packet, NetFlags flags ) => Sent?.Invoke( packet.Span.ToArray() );
		internal override void InternalRecv( Sandbox.Network.NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}
}
