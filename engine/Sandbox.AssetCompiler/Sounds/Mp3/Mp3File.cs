using System.Buffers.Binary;
using Borealis.Source2.Sounds;

namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>Reads mp3 files, and those of layers 1 and 2.</summary>
static class Mp3File
{
	/// <summary>Samples the decoder itself adds before the sound.</summary>
	const int DecoderDelay = 529;

	public static SoundSource Read( byte[] file )
	{
		// The runtime plays all but the tag at the start
		var start = SoundSource.TagBytes( file );
		var (audio, end) = Trim( file, start );
		var stream = new Mp3Stream( file, audio, end );
		if ( stream.Frames.Count == 0 ) throw new CompileException( "There's no mp3 sound in it" );

		var first = stream.Frames[0];
		var channels = first.Header.Channels;
		var delay = 0;
		var last = int.MaxValue;
		if ( ReadInfo( file.AsSpan( first.Offset, first.Size ), first.Header, ref delay, ref last ) )
		{
			stream = new Mp3Stream( file, first.Offset + first.Size, end );
		}
		var frames = Math.Min( stream.Samples, last ) - delay;
		if ( frames <= 0 ) throw new CompileException( "There's no sound in it" );
		if ( (long)frames * channels > Array.MaxLength ) throw new CompileException( "The sound is too long" );
		var original = new CompiledSound( SoundEncoding.Mp3, first.Header.Rate, channels, frames, file.AsMemory( start ) );
		return new SoundSource( first.Header.Rate, channels, frames, original, () => Mp3Decoder.Decode( stream, channels, delay, frames ) );
	}

	/// <summary>Finds the sound between other tags.</summary>
	static (int Start, int End) Trim( ReadOnlySpan<byte> data, int start )
	{
		var end = data.Length;
		if ( end - start > 128 && data[(end - 128)..].StartsWith( "TAG"u8 ) ) end -= 128;
		if ( end - start > 32 && data[(end - 32)..].StartsWith( "APETAGEX"u8 ) )
		{
			var size = 32 + (long)BinaryPrimitives.ReadUInt32LittleEndian( data[(end - 20)..] );
			if ( size < end - start ) end -= (int)size;
		}
		while ( SoundSource.TagBytes( data[start..end] ) is > 0 and var bytes )
		{
			var footer = (data[start + 5] & 0x10) != 0 ? 10 : 0;
			start = Math.Min( end, start + bytes + footer );
		}
		return (start, end);
	}

	/// <summary>
	/// Reads what encoders say of the whole sound in place of the first frame's. Returns false if there's sound in it.
	/// </summary>
	/// <param name="delay">How many samples come before the sound.</param>
	/// <param name="last">Where it ends.</param>
	static bool ReadInfo( ReadOnlySpan<byte> frame, Mp3Header header, ref int delay, ref int last )
	{
		if ( header.Layer != 3 ) return false;
		var bits = new BitReader( frame[Mp3Header.Size..] );
		new Mp3SideInfo().Read( ref bits, header );
		var info = frame[(Mp3Header.Size + bits.Position / 8)..];
		if ( info.Length < 8 || !info.StartsWith( "Xing"u8 ) && !info.StartsWith( "Info"u8 ) ) return false;

		// Then how many frames and bytes there are, where to seek to, and how good it is, if it says so
		var flags = info[7];
		var at = 8;
		var frames = 0u;
		if ( (flags & 1) != 0 && info.Length >= at + 4 ) frames = BinaryPrimitives.ReadUInt32BigEndian( info[at..] );
		if ( (flags & 1) != 0 ) at += 4;
		if ( (flags & 2) != 0 ) at += 4;
		if ( (flags & 4) != 0 ) at += 100;
		if ( (flags & 8) != 0 ) at += 4;

		// Then what made it, and how many samples there are too many at both ends
		var after = 0;
		if ( at < info.Length && info[at] != 0 && at + 21 + 14 < info.Length )
		{
			delay = (info[at + 21] << 4 | info[at + 22] >> 4) + DecoderDelay;
			after = Math.Max( 0, ((info[at + 22] & 15) << 8 | info[at + 23]) - DecoderDelay );
		}
		var samples = (long)frames * header.Samples;
		if ( samples > after ) last = (int)Math.Min( int.MaxValue, samples - after );
		return true;
	}
}
