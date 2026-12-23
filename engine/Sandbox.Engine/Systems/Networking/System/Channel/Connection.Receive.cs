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

	/// <summary>
	/// Whether anything arrived since <see cref="NetworkSystem"/> last looked, and for how many seconds nothing has.
	/// </summary>
	internal bool HeardFrom { get; set; }
	internal int SilentSeconds { get; set; }

	// Per-connection chunk reassembly buffer, grown on demand to the high-water mark.
	// _chunkBufferLength == -1 signals "no assembly in progress".
	byte[] _chunkBuffer;
	int _chunkBufferLength = -1;
	uint _chunkExpectedIndex;
	uint _chunkTotal;
	RealTimeSince _chunkStarted;

	// A client's buffer goes once it's bigger than this, the host's is kept for its next message
	const int KeptChunkBuffer = 1024 * 1024;

	/// <summary>
	/// Entry point for all incoming transport packets. Handles chunk reassembly transparently;
	/// fully assembled (or non-chunked) payloads are decoded and dispatched to <paramref name="handler"/>.
	/// <paramref name="arrived"/> is when the transport got it, for one that queues them, by <see cref="RealTime.NowDouble"/>.
	/// </summary>
	internal void OnRawPacketReceived( ReadOnlySpan<byte> rawPacket, NetworkSystem.MessageHandler handler, double? arrived = null )
	{
		LastPacketReceived = 0;
		HeardFrom = true;
		_arrived = arrived ?? RealTime.NowDouble;

		if ( rawPacket.Length < 1 || !TakeMessage() ) return;

		var encoded = rawPacket;
		ReadOnlySpan<byte> payload;

		try
		{
			if ( rawPacket[0] == FlagChunk && !AssembleChunk( rawPacket, out encoded ) ) return;
			if ( !TakeData( DecodedSize( encoded ) ) ) return;

			payload = Decode( encoded, JoinBaseline );
		}
		catch ( Exception e )
		{
			// Drop the bad packet and keep draining. A throw here would abort the whole drain loop and
			// back up the incoming channel, starving every client until the server restarts.
			RefuseMalformed( e, rawPacket.Length );
			return;
		}

		try
		{
			Deliver( encoded.Length, payload, handler );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error handling a packet ({rawPacket.Length}b) from {this}" );
		}

		if ( !IsHost && _chunkBufferLength < 0 && _chunkBuffer?.Length > KeptChunkBuffer )
			_chunkBuffer = null;
	}

	/// <summary>
	/// Returns true with the whole message once its last chunk is in.
	/// </summary>
	private bool AssembleChunk( ReadOnlySpan<byte> rawPacket, out ReadOnlySpan<byte> encoded )
	{
		try
		{
			return AssembleChunkInternal( rawPacket, out encoded );
		}
		catch
		{
			// Abandon any partial assembly so the next chunk can't extend a buffer with a gap in it.
			// Reassembly only restarts on the next index==0 packet.
			_chunkBufferLength = -1;
			throw;
		}
	}

	private bool AssembleChunkInternal( ReadOnlySpan<byte> rawPacket, out ReadOnlySpan<byte> encoded )
	{
		encoded = default;

		if ( rawPacket.Length < 9 ) throw new InvalidDataException( "Chunk packet too short" );

		var index = BinaryPrimitives.ReadUInt32LittleEndian( rawPacket.Slice( 1 ) );
		var total = BinaryPrimitives.ReadUInt32LittleEndian( rawPacket.Slice( 5 ) );
		var chunkData = rawPacket.Slice( 9 );

		if ( total <= 1 ) throw new InvalidDataException( "Chunk total must be > 1" );
		if ( total > MaxChunks ) throw new InvalidDataException( $"Chunk total {total} exceeds {MaxChunks} limit" );
		if ( index >= total ) throw new InvalidDataException( $"chunkIndex {index} >= total {total}" );

		if ( index == 0 )
		{
			_chunkBufferLength = -1;

			if ( total > MaxReceivedChunks )
			{
				RefuseSize( (long)total * MaxChunkSize );
				return false;
			}

			_chunkBufferLength = 0;
			_chunkExpectedIndex = 0;
			_chunkTotal = total;
			_chunkStarted = 0;
		}

		//
		// This can happen when leaving a lobby (usually during connect) and then rejoining:
		// packets from the previous connection arrive after the new one has started.
		// It's also the rest of a message we've given up on.
		//
		if ( _chunkBufferLength < 0 )
		{
			WarnDropped( $"chunk {index + 1} of {total} with no assembly in progress" );
			return false;
		}

		// Chunks must arrive in strict sequential order. Out-of-order or duplicate chunks
		// would silently corrupt the reassembled payload.
		if ( index != _chunkExpectedIndex || total != _chunkTotal )
			throw new InvalidDataException( $"Expected chunk {_chunkExpectedIndex} of {_chunkTotal} but received {index} of {total} from {this}" );

		_chunkExpectedIndex++;

		if ( chunkData.Length > MaxChunkSize )
			throw new InvalidDataException( $"Chunk payload {chunkData.Length}b exceeds MaxChunkSize ({MaxChunkSize}b) from {this}" );

		GrowChunkBuffer( _chunkBufferLength + chunkData.Length, (int)total * MaxChunkSize );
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

		if ( index + 1 < total ) return false; // Not the final chunk yet.

		encoded = _chunkBuffer.AsSpan( 0, _chunkBufferLength );
		_chunkBufferLength = -1;
		return true;
	}

	/// <summary>
	/// The host's buffer is made for the whole message at once. A client's only grows as it arrives, so that saying a
	/// message is big isn't enough to make us find the memory for it.
	/// </summary>
	private void GrowChunkBuffer( int needed, int whole )
	{
		var length = _chunkBuffer?.Length ?? 0;
		if ( length >= needed ) return;

		var size = IsHost ? whole : (int)Math.Clamp( length * 2L, needed, Math.Max( needed, whole ) );
		var buffer = GC.AllocateUninitializedArray<byte>( size );
		_chunkBuffer.AsSpan( 0, _chunkBufferLength ).CopyTo( buffer );
		_chunkBuffer = buffer;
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

	private void Deliver( int encodedLength, ReadOnlySpan<byte> payload, NetworkSystem.MessageHandler handler )
	{
		// Compressed size by message. An RPC's is counted by method as it's handled, see TakeReceivedRpc
		if ( payload.Length > 0 && (Profiler.RecordsNetwork || NetworkDebugSystem.Collects) )
		{
			if ( (InternalMessageType)payload[0] == InternalMessageType.Rpc )
				_receivedRpc = (encodedLength, payload.Length);
			else
				NetworkDebugSystem.TrackWire( Networking.GetMessageCategory( payload ), encodedLength, decoded: payload.Length );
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
