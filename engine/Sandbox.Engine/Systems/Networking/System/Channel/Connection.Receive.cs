using Sandbox.Network;
using System.Buffers.Binary;
using System.IO;

namespace Sandbox;

public abstract partial class Connection
{
	/// <summary>
	/// Time since any packet arrived from this connection, chunks included, or since it was created.
	/// </summary>
	internal RealTimeSince LastPacketReceived { get; private set; } = 0;

	// Per-connection chunk reassembly buffer, grown on demand to the high-water mark.
	// _chunkBufferLength == -1 signals "no assembly in progress".
	byte[] _chunkBuffer;
	int _chunkBufferLength = -1;
	uint _chunkExpectedIndex;
	RealTimeSince _chunkStarted;

	/// <summary>
	/// Entry point for all incoming transport packets. Handles chunk reassembly transparently;
	/// fully assembled (or non-chunked) payloads are decoded and dispatched to <paramref name="handler"/>.
	/// </summary>
	internal void OnRawPacketReceived( ReadOnlySpan<byte> rawPacket, NetworkSystem.MessageHandler handler )
	{
		LastPacketReceived = 0;

		try
		{
			if ( rawPacket.Length < 1 ) return;

			if ( rawPacket[0] == FlagChunk )
			{
				AssembleChunk( rawPacket, handler );
				return;
			}

			DeliverDecoded( rawPacket, handler );
		}
		catch ( Exception e )
		{
			// Drop the bad packet and keep draining. A throw here would abort the whole drain loop and
			// back up the incoming channel, starving every client until the server restarts.
			Log.Warning( e, $"Dropping malformed packet ({rawPacket.Length}b) from {this}" );
		}
	}

	private void AssembleChunk( ReadOnlySpan<byte> rawPacket, NetworkSystem.MessageHandler handler )
	{
		try
		{
			AssembleChunkInternal( rawPacket, handler );
		}
		catch
		{
			// Abandon any partial assembly so the next chunk can't extend a buffer with a gap in it.
			// Reassembly only restarts on the next index==0 packet.
			_chunkBufferLength = -1;
			throw;
		}
	}

	private void AssembleChunkInternal( ReadOnlySpan<byte> rawPacket, NetworkSystem.MessageHandler handler )
	{
		if ( rawPacket.Length < 9 ) throw new InvalidDataException( "Chunk packet too short" );

		var index = BinaryPrimitives.ReadUInt32LittleEndian( rawPacket.Slice( 1 ) );
		var total = BinaryPrimitives.ReadUInt32LittleEndian( rawPacket.Slice( 5 ) );
		var chunkData = rawPacket.Slice( 9 );

		if ( index + 1 > total ) throw new InvalidDataException( $"chunkIndex {index} >= total {total}" );
		if ( total <= 1 ) throw new InvalidDataException( "Chunk total must be > 1" );
		if ( total > MaxChunks ) throw new InvalidDataException( $"Chunk total {total} exceeds {MaxChunks} limit" );

		if ( index == 0 )
		{
			// Grow the owned buffer to fit this message if needed.
			var required = (int)total * MaxChunkSize;
			if ( _chunkBuffer == null || _chunkBuffer.Length < required )
				_chunkBuffer = GC.AllocateUninitializedArray<byte>( required );
			_chunkBufferLength = 0;
			_chunkExpectedIndex = 0;
			_chunkStarted = 0;
		}

		//
		// This can happen when leaving a lobby (usually during connect) and then rejoining:
		// packets from the previous connection arrive after the new one has started.
		//
		if ( _chunkBufferLength < 0 )
			throw new InvalidDataException( $"Received chunk {index + 1} of {total} with no assembly in progress for {this}" );

		// Chunks must arrive in strict sequential order. Out-of-order or duplicate chunks
		// would silently corrupt the reassembled payload.
		if ( index != _chunkExpectedIndex )
			throw new InvalidDataException( $"Expected chunk {_chunkExpectedIndex} but received {index} of {total} from {this}" );

		_chunkExpectedIndex++;

		if ( chunkData.Length > MaxChunkSize )
			throw new InvalidDataException( $"Chunk payload {chunkData.Length}b exceeds MaxChunkSize ({MaxChunkSize}b) from {this}" );

		if ( _chunkBufferLength + chunkData.Length > _chunkBuffer.Length )
			throw new InvalidDataException( $"Chunk overflows reassembly buffer ({_chunkBufferLength} + {chunkData.Length} > {_chunkBuffer.Length}) from {this}" );

		chunkData.CopyTo( _chunkBuffer.AsSpan( _chunkBufferLength ) );
		_chunkBufferLength += chunkData.Length;

		// A joiner has nothing else to watch while its snapshot comes down. The size is to the nearest chunk.
		if ( Local?.State == ChannelState.MountVPKs && LoadingScreen.TrackDownload( "snapshot", "Snapshot" ) is { } download )
		{
			download.TotalSize = (long)total * MaxChunkSize;
			download.Downloaded = _chunkBufferLength;
			download.Mbps = index + 1 < total && _chunkStarted > 0.5f ? _chunkBufferLength * 8.0 / (1024 * 1024) / _chunkStarted : 0;
			download.IsComplete = index + 1 == total;
		}

		if ( index + 1 < total ) return; // Not the final chunk yet.

		var assembledLength = _chunkBufferLength;
		_chunkBufferLength = -1;
		// _chunkBuffer is intentionally kept, it will be reused for the next chunked message.

		DeliverDecoded( _chunkBuffer.AsSpan( 0, assembledLength ), handler );
	}

	// The RPC being received, for its handler to count by method. Main thread, like dispatch
	static (int Wire, int Decoded) _receivedRpc;

	/// <summary>
	/// The compressed and decoded size of the RPC being received, once: zero for one that didn't come straight off the wire.
	/// </summary>
	internal static (int Wire, int Decoded) TakeReceivedRpc()
	{
		var sizes = _receivedRpc;
		_receivedRpc = default;
		return sizes;
	}

	private void DeliverDecoded( ReadOnlySpan<byte> encoded, NetworkSystem.MessageHandler handler )
	{
		var payload = Decode( encoded, JoinBaseline );

		// Compressed size by message. An RPC's is counted by method as it's handled, see TakeReceivedRpc
		if ( payload.Length > 0 && (Profiler.RecordsNetwork || NetworkDebugSystem.Collects) )
		{
			if ( (InternalMessageType)payload[0] == InternalMessageType.Rpc )
				_receivedRpc = (encoded.Length, payload.Length);
			else
				NetworkDebugSystem.TrackWire( Networking.GetMessageCategory( payload ), encoded.Length, decoded: payload.Length );
		}

		using var stream = ByteStream.CreateReader( payload );
		try
		{
			handler( new NetworkSystem.NetworkMessage { Source = this, Data = stream } );
		}
		finally
		{
			// Unless its handler took it: an RPC held while joining or dropped mustn't leave it for one handled later
			_receivedRpc = default;
		}
		MessagesRecieved++;
	}
}
