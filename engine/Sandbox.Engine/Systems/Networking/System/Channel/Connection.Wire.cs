using Sandbox.Compression;
using Sandbox.Network;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using NetworkLog = Sandbox.Diagnostics.DevTools.NetworkLog;

namespace Sandbox;

public abstract partial class Connection
{
	// Transport-level wire flags — the first byte of every packet sent or received.
	internal const byte FlagRaw = 0; // [FlagRaw:1][data:N]               — no origLen needed
	internal const byte FlagCompressed = 1; // [FlagCompressed:1][origLen:4][lz4:N]
	internal const byte FlagChunk = 2; // [FlagChunk:1][index:4][total:4][data:N]
	internal const byte FlagZstd = 3; // [FlagZstd:1][origLen:4][baseline:8][zstd:N], zero hash means standalone

	const int CompressedHeader = 1 + sizeof( int );
	const int ZstdHeader = CompressedHeader + sizeof( ulong );

	private const int MinimumCompressionByteCount = 128;

	/// <summary>
	/// Upper bound on decompressed payload size. Any compressed packet claiming a
	/// larger original length is treated as corrupt/malicious and rejected.
	/// </summary>
	private const int MaxDecompressedByteSize = 256 * 1024 * 1024;

	// Static decode buffer — all decoding is synchronous on the network tick thread,
	// so a single shared buffer with grow-to-high-water-mark is safe and zero-GC after warmup.
	static byte[] _decodeBuffer;

	/// <summary>
	/// Encode into a pooled packet the caller releases. Snapshots can use a longer
	/// compression window to match repeated data across objects.
	/// </summary>
	internal static NetPacket EncodePacket( ReadOnlySpan<byte> src, bool count = true, Connection peer = null )
		=> EncodePacket( src, count, peer, FlagCompressed, null );

	static NetPacket EncodePacket( ReadOnlySpan<byte> src, bool count, Connection peer, byte codec, SnapshotBaseline baseline )
	{
		if ( count ) RecordSent( src, peer );

		int header = codec == FlagZstd ? ZstdHeader : CompressedHeader;
		var compress = src.Length > MinimumCompressionByteCount;

		// Big enough for the raw bytes too, in case compression doesn't help
		var packet = NetPacket.Rent( compress ? header + LZ4.MaxCompressedSize( src.Length ) : 1 + src.Length );
		if ( Profiler.RecordsNetwork || NetworkDebugSystem.CollectsThisFrame )
		{
			packet.WireName = SendingName ?? (src.Length > 0 ? Networking.GetMessageCategory( src ) : null);
			packet.DecodedLength = src.Length;
		}

		if ( compress )
		{
			var target = packet.Buffer.AsSpan( header );
			var compressedLength = Compress( src, target, codec, baseline );
			if ( compressedLength > 0 && compressedLength + header < src.Length + 1 )
			{
				packet.Buffer[0] = codec;
				BinaryPrimitives.WriteInt32LittleEndian( packet.Buffer.AsSpan( 1 ), src.Length );
				if ( codec == FlagZstd )
					BinaryPrimitives.WriteUInt64LittleEndian( packet.Buffer.AsSpan( CompressedHeader ), baseline?.Hash ?? 0 );
				packet.SetLength( header + compressedLength );
				return packet;
			}
		}

		packet.Buffer[0] = FlagRaw;
		src.CopyTo( packet.Buffer.AsSpan( 1 ) );
		packet.SetLength( 1 + src.Length );
		return packet;
	}

	static int Compress( ReadOnlySpan<byte> src, Span<byte> target, byte codec, SnapshotBaseline baseline )
	{
		if ( codec == FlagCompressed )
			return LZ4.CompressBlock( src, target );

		// Larger tables pay off when much of a large snapshot can match the authored scene.
		// Runtime objects compress faster with the smaller tables.
		bool large = src.Length >= 2 * 1024 * 1024;
		int level = large ? 2 : 1;
		if ( baseline is not null )
		{
			if ( !large ) level = 3;
			else if ( baseline.Length >= src.Length / 2 ) level = 5;
		}

		using var dictionary = baseline?.CreateDictionary( level );
		bool success = dictionary is null
			? ZstandardEncoder.TryCompress( src, target, out var length, level, SnapshotBaseline.WindowLog )
			: ZstandardEncoder.TryCompress( src, target, out length, dictionary, SnapshotBaseline.WindowLog );
		return success ? length : 0;
	}

	internal static byte[] EncodeSnapshot( ReadOnlySpan<byte> src, SnapshotBaseline baseline = null, bool count = true )
	{
		var packet = src.Length < 16 * 1024
			? EncodePacket( src, count )
			: EncodePacket( src, count, null, FlagZstd, baseline );
		try
		{
			return packet.Span.ToArray();
		}
		finally
		{
			packet.Release();
		}
	}

	/// <summary>
	/// What the message being sent from this thread is called, for its packets' <see cref="NetPacket.WireName"/>: an
	/// RPC's method. Null names a packet by its message type.
	/// </summary>
	[ThreadStatic] internal static string SendingName;

	/// <inheritdoc cref="EncodePacket(ReadOnlySpan{byte}, bool, Connection)"/>
	internal static NetPacket EncodePacket( ByteStream stream ) => EncodePacket( stream.ToSpan() );

	// Once per message however many peers get it. RPCs are counted by method, relays by what they carry
	internal static void RecordSent( ReadOnlySpan<byte> message, Connection peer = null, Guid targetId = default )
	{
		if ( message.IsEmpty || (InternalMessageType)message[0] is InternalMessageType.Rpc or InternalMessageType.Multicast )
			return;

		var packed = (InternalMessageType)message[0] is InternalMessageType.Packed or InternalMessageType.Request or InternalMessageType.Response;
		var collect = packed && NetworkDebugSystem.Collects;
		var name = ProfileSent( message, collect );
		if ( collect )
			NetworkDebugSystem.TrackPackedMessage( name, message.Length, outbound: true, peer, targetId );
	}

	// Detached snapshots are encoded on a worker. Only the pre-resolved peer label can be read there.
	internal static void RecordSentSnapshot( ReadOnlySpan<byte> message, string peer )
	{
		var name = ProfileSent( message, peer is not null );
		if ( peer is not null )
			NetworkLog.PreparedSnapshot( name, message.Length, peer );
	}

	static string ProfileSent( ReadOnlySpan<byte> message, bool needsName )
	{
		var recording = Profiler.RecordsNetwork;
		if ( !recording && !needsName ) return null;

		var name = Networking.GetMessageCategory( message );
		if ( recording )
			Profiler.RecordNetwork( Profiler.NetworkKind.Message, name, message.Length, true );
		return name;
	}

	/// <summary>
	/// Decode a raw, LZ4 or Zstandard wire payload.
	/// <see cref="FlagChunk"/> packets must be fully reassembled by <see cref="OnRawPacketReceived"/>
	/// before reaching this method.
	/// Returns a span into either the source data (raw) or the static <see cref="_decodeBuffer"/> (compressed).
	/// The span is only valid until the next call to <see cref="Decode"/>.
	/// </summary>
	internal static ReadOnlySpan<byte> Decode( ReadOnlySpan<byte> data, SnapshotBaseline baseline = null )
	{
		if ( data.Length < 1 )
			return ReadOnlySpan<byte>.Empty;

		switch ( data[0] )
		{
			case FlagRaw:
				return data.Slice( 1 );
			case FlagCompressed:
			case FlagZstd:
				{
					int headerSize = data[0] == FlagZstd ? ZstdHeader : CompressedHeader;
					if ( data.Length < headerSize )
						throw new InvalidDataException( $"Compressed packet too short ({data.Length}b, need {headerSize}b)" );

					var origLen = BinaryPrimitives.ReadInt32LittleEndian( data.Slice( 1, sizeof( int ) ) );
					if ( origLen <= 0 || origLen > MaxDecompressedByteSize )
						throw new InvalidDataException( $"Compressed origLen {origLen} out of range (1..{MaxDecompressedByteSize})" );

					// Grow to high-water mark; never returned — zero GC after warmup.
					if ( _decodeBuffer == null || _decodeBuffer.Length < origLen )
						_decodeBuffer = GC.AllocateUninitializedArray<byte>( origLen );

					var destination = _decodeBuffer.AsSpan( 0, origLen );
					Decompress( data, destination, baseline );

					Networking.TryRecordMessage( destination );
					return destination;
				}
			default:
				throw new InvalidOperationException( $"Unknown wire flag {data[0]}" );
		}
	}

	internal static void Decompress( ReadOnlySpan<byte> packet, Span<byte> destination, SnapshotBaseline baseline = null )
	{
		int written;
		if ( packet[0] == FlagCompressed )
			written = LZ4.DecompressBlock( packet[CompressedHeader..], destination );
		else
		{
			var hash = BinaryPrimitives.ReadUInt64LittleEndian( packet[CompressedHeader..] );
			if ( hash != 0 && hash != baseline?.Hash )
				throw new InvalidDataException( "Snapshot scene baseline mismatch" );

			var compressed = packet[ZstdHeader..];
			using var dictionary = hash == 0 ? null : baseline.CreateDictionary();
			bool success = dictionary is null
				? ZstandardDecoder.TryDecompress( compressed, destination, out written )
				: ZstandardDecoder.TryDecompress( compressed, destination, out written, dictionary );
			if ( !success )
				throw new InvalidDataException( "Invalid Zstandard payload" );
		}

		if ( written != destination.Length )
			throw new InvalidDataException( $"Decompressed {written}b but header claimed {destination.Length}b" );
	}

	/// <summary>
	/// Build a transport-level chunk packet: <c>[FlagChunk:1][index:4][total:4][data:N]</c>.
	/// Chunks carry raw slices of an already-encoded (possibly compressed) payload.
	/// Chunk header is 9 bytes vs the old 14-byte envelope.
	/// </summary>
	internal static byte[] BuildChunkPacket( ReadOnlySpan<byte> chunk, int chunkIndex, int totalChunks )
	{
		var result = GC.AllocateUninitializedArray<byte>( 1 + sizeof( uint ) + sizeof( uint ) + chunk.Length ); // 9-byte header
		result[0] = FlagChunk;
		BinaryPrimitives.WriteUInt32LittleEndian( result.AsSpan( 1 ), (uint)chunkIndex );
		BinaryPrimitives.WriteUInt32LittleEndian( result.AsSpan( 5 ), (uint)totalChunks );
		chunk.CopyTo( result.AsSpan( 9 ) );
		return result;
	}
}
