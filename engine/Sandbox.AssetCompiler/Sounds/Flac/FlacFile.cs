using System.Buffers.Binary;
using Sandbox.AssetCompiler.Sounds.Ogg;

namespace Sandbox.AssetCompiler.Sounds.Flac;

/// <summary>Reads FLAC files.</summary>
static class FlacFile
{
	const int InfoSize = 34;
	const int MostChannels = 8;

	static readonly ushort[] Checks = MakeChecks();

	readonly record struct Frame( ReadOnlyMemory<byte> Data, FlacHeader Header, int Start );

	/// <summary>What the file says all frames have.</summary>
	readonly record struct Info( int Rate, int Channels, int Bits, long Samples );

	static ushort[] MakeChecks()
	{
		var checks = new ushort[256];
		for ( var i = 0; i < 256; i++ )
		{
			var check = i << 8;
			for ( var bit = 0; bit < 8; bit++ ) check = check << 1 ^ ((check & 0x8000) != 0 ? 0x18005 : 0);
			checks[i] = (ushort)check;
		}
		return checks;
	}

	public static SoundSource Read( byte[] file )
	{
		var data = file.AsMemory( SoundSource.TagBytes( file ) );
		if ( data.Span.StartsWith( "OggS"u8 ) ) return OggSound.Read( file );
		if ( !data.Span.StartsWith( "fLaC"u8 ) ) throw new CompileException( "It isn't a FLAC file" );
		data = data[4..];

		var info = default( Info );
		for ( var last = false; !last; )
		{
			if ( data.Length < 4 ) throw new CompileException( "The file ends before its sound" );
			last = (data.Span[0] & 0x80) != 0;
			var kind = data.Span[0] & 0x7f;
			var size = data.Span[1] << 16 | data.Span[2] << 8 | data.Span[3];
			if ( data.Length < 4 + size ) throw new CompileException( "The file ends before its sound" );
			if ( kind == 0 ) info = ReadInfo( data.Span.Slice( 4, size ) );
			data = data[(4 + size)..];
		}
		return Make( info, Split( data, info ) );
	}

	/// <summary>Reads FLAC in an Ogg file, which has a frame in each packet.</summary>
	public static SoundSource Read( OggStream stream )
	{
		var start = stream.Packets[0].Data.Span;
		if ( start.Length < 17 + InfoSize || !start[9..].StartsWith( "fLaC\0"u8 ) ) throw new CompileException( "Its FLAC header isn't valid" );
		var info = ReadInfo( start[17..] );
		var frames = new List<Frame>();
		var samples = 0L;
		foreach ( var packet in stream.Packets )
		{
			if ( !TryReadHeader( packet.Data.Span, info, out var header ) || Check( packet.Data.Span ) != 0 ) continue;
			Add( frames, new Frame( packet.Data, header, 0 ), ref samples );
		}
		return Make( info, frames );
	}

	static Info ReadInfo( ReadOnlySpan<byte> data )
	{
		if ( data.Length < InfoSize ) throw new CompileException( "Its FLAC header isn't valid" );
		var packed = BinaryPrimitives.ReadUInt64BigEndian( data[10..] );
		return new Info( (int)(packed >> 44), (int)(packed >> 41 & 7) + 1, (int)(packed >> 36 & 31) + 1, (long)(packed & 0xfffffffff) );
	}

	static void Add( List<Frame> frames, Frame frame, ref long samples )
	{
		frames.Add( frame with { Start = (int)samples } );
		samples += frame.Header.Samples;
		if ( samples > int.MaxValue ) throw new CompileException( "The sound is too long" );
	}

	static int BitsOf( FlacHeader header, Info info ) => header.Bits > 0 ? header.Bits : info.Bits;

	static bool TryReadHeader( ReadOnlySpan<byte> data, Info info, out FlacHeader header )
	{
		return FlacHeader.TryRead( data, out header ) && header.Channels == info.Channels;
	}

	/// <summary>Finds where each frame ends, which is where its check comes out and another starts. Damaged ones are left out.</summary>
	static List<Frame> Split( ReadOnlyMemory<byte> data, Info info )
	{
		var frames = new List<Frame>();
		var samples = 0L;
		var span = data.Span;

		// Don't look for the end of what may not be a frame over and over
		var patience = 1L << 28;
		long[][] samplesOfOne = [];
		for ( var at = 0; at < span.Length; )
		{
			if ( !TryReadHeader( span[at..], info, out var header ) )
			{
				var next = span[(at + 1)..].IndexOf( (byte)0xff );
				if ( next < 0 ) break;
				at += 1 + next;
				continue;
			}

			var most = header.Size + (long)header.Samples * header.Channels * 5 + 1024;
			var rest = span.Slice( at, (int)Math.Min( most, span.Length - at ) );
			var size = EndOf( rest, info, at + rest.Length == span.Length );
			if ( size == 0 )
			{
				// Something else can come after it, as tags do after the last one. Decoding it says where it ends, but takes longer
				if ( samplesOfOne.Length == 0 || samplesOfOne[0].Length < header.Samples ) samplesOfOne = [.. Enumerable.Range( 0, info.Channels ).Select( _ => new long[header.Samples] )];
				if ( FlacFrame.TryDecode( rest, header, BitsOf( header, info ), samplesOfOne, out var decoded ) && decoded + 2 <= rest.Length && Check( rest[..(decoded + 2)] ) == 0 ) size = decoded + 2;
			}
			if ( size > 0 )
			{
				Add( frames, new Frame( data.Slice( at, size ), header, 0 ), ref samples );
				at += size;
				continue;
			}
			patience -= rest.Length;
			if ( patience < 0 ) throw new CompileException( "Too much of the file is damaged" );
			at++;
		}
		return frames;
	}

	static int EndOf( ReadOnlySpan<byte> data, Info info, bool isLast )
	{
		var check = 0;
		for ( var i = 0; i < data.Length; i++ )
		{
			check = (ushort)(check << 8 ^ Checks[check >> 8 ^ data[i]]);
			if ( check != 0 || i < 8 ) continue;
			var rest = data[(i + 1)..];
			if ( rest.IsEmpty ? isLast : rest[0] == 0xff && TryReadHeader( rest, info, out _ ) ) return i + 1;
		}
		return 0;
	}

	static int Check( ReadOnlySpan<byte> data )
	{
		var check = 0;
		foreach ( var value in data ) check = (ushort)(check << 8 ^ Checks[check >> 8 ^ value]);
		return check;
	}

	static SoundSource Make( Info info, List<Frame> frames )
	{
		if ( info.Rate == 0 ) throw new CompileException( "Its FLAC header isn't valid" );
		if ( frames.Count == 0 ) throw new CompileException( "There's no sound in it" );
		var count = (long)frames[^1].Start + frames[^1].Header.Samples;
		if ( info.Samples > 0 ) count = Math.Min( count, info.Samples );
		if ( count * info.Channels > Array.MaxLength ) throw new CompileException( "The sound is too long" );
		return new SoundSource( info.Rate, info.Channels, (int)count, null, () => Decode( info, frames, (int)count ) );
	}

	static float[] Decode( Info info, List<Frame> frames, int count )
	{
		var result = new float[count * info.Channels];
		var most = frames.Max( x => x.Header.Samples );
		Parallel.ForEach( frames, () => Enumerable.Range( 0, info.Channels ).Select( _ => new long[most] ).ToArray(), ( frame, state, samples ) =>
		{
			var bits = BitsOf( frame.Header, info );
			if ( !FlacFrame.TryDecode( frame.Data.Span, frame.Header, bits, samples, out _ ) ) return samples;
			var scale = MathF.ScaleB( 1, 1 - bits );
			for ( var i = 0; i < info.Channels; i++ )
			{
				var channel = samples[i].AsSpan( 0, Math.Clamp( count - frame.Start, 0, frame.Header.Samples ) );
				var at = frame.Start * info.Channels + i;
				foreach ( var sample in channel )
				{
					result[at] = sample * scale;
					at += info.Channels;
				}
			}
			return samples;
		}, _ => { } );
		return result;
	}
}
