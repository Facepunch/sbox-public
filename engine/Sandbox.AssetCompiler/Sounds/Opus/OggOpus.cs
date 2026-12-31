using System.Buffers.Binary;
using Sandbox.AssetCompiler.Sounds.Ogg;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Takes Opus sound out of an Ogg file as it is.</summary>
static class OggOpus
{
	const int HeaderSize = 19;

	public static SoundSource Read( OggFile file, OggStream stream )
	{
		if ( file.Streams.Exists( x => x.Part != stream.Part ) ) throw new CompileException( "It has several sounds one after another" );
		var packets = stream.Packets;
		var header = packets[0].Data.Span;
		if ( header.Length < HeaderSize || header[8] >> 4 != 0 ) throw new CompileException( "Its Opus header isn't valid" );
		int channels = header[9];
		if ( header[18] != 0 || channels is < 1 or > 2 ) throw new CompileException( $"It has {channels} channels. Opus sounds can have 1 or 2" );
		if ( packets.Count < 3 || !packets[1].Data.Span.StartsWith( "OpusTags"u8 ) ) throw new CompileException( "There's no sound in it" );
		int skip = BinaryPrimitives.ReadUInt16LittleEndian( header[10..] );
		int gain = BinaryPrimitives.ReadInt16LittleEndian( header[16..] );

		// Each packet says how long it is, which has to agree with where the file says it ends
		var sound = new List<ReadOnlyMemory<byte>>( packets.Count - 2 );
		Span<short> sizes = stackalloc short[OpusPacket.MostFrames];
		var samples = 0L;
		for ( var i = 2; i < packets.Count; i++ )
		{
			if ( !OpusPacket.TryRead( packets[i].Data.Span, sizes, out var packet ) ) throw new CompileException( $"Its Opus packet {i - 2} isn't valid" );
			sound.Add( packets[i].Data );
			samples += packet.Samples;
			if ( packets[i].Position > samples ) throw new CompileException( "Some of the sound before its start or in it is missing" );
		}
		var frames = (stream.Length < 0 ? samples : stream.Length) - skip;
		if ( frames <= 0 ) throw new CompileException( "There's no sound in it" );
		if ( samples > int.MaxValue ) throw new CompileException( "The sound is too long" );
		var original = OpusSound.Create( [.. sound], channels, (int)frames, skip, gain );
		return new SoundSource( OpusEncoder.Rate, channels, (int)frames, original, () => OpusSound.Decode( original ) );
	}
}
