using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Borealis.Source2.Sounds;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Reads .wav files: plain samples of any size, or Microsoft's ADPCM.</summary>
static class WaveFile
{
	const int Pcm = 1, Adaptive = 2, Float = 3, Extensible = 0xfffe;

	public static SoundSource Read( byte[] file )
	{
		if ( file.Length < 12 || !file.AsSpan( 0, 4 ).SequenceEqual( "RIFF"u8 ) || !file.AsSpan( 8, 4 ).SequenceEqual( "WAVE"u8 ) )
			throw new CompileException( "It isn't a wav file" );

		var format = Memory<byte>.Empty;
		var parts = new List<Memory<byte>>();
		for ( var at = 12L; at + 8 <= file.Length; )
		{
			var name = file.AsSpan( (int)at, 4 );
			var size = BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( (int)at + 4 ) );

			// Files whose writer didn't know their size at the start say they're longer than they are
			var chunk = file.AsMemory( (int)at + 8, (int)Math.Min( size, file.Length - at - 8 ) );
			if ( name.SequenceEqual( "fmt "u8 ) && format.IsEmpty ) format = chunk;
			else if ( name.SequenceEqual( "data"u8 ) ) parts.Add( chunk );
			at += 8 + (long)size + (size & 1);
		}
		if ( format.Length < 16 ) throw new CompileException( "The wav file doesn't say what format it's in" );
		var data = Join( parts );
		if ( data.IsEmpty ) throw new CompileException( "The wav file has no samples" );

		var fields = format.Span;
		int tag = BinaryPrimitives.ReadUInt16LittleEndian( fields );
		int channels = BinaryPrimitives.ReadUInt16LittleEndian( fields[2..] );
		var rate = BinaryPrimitives.ReadInt32LittleEndian( fields[4..] );
		int align = BinaryPrimitives.ReadUInt16LittleEndian( fields[12..] );
		int bits = BinaryPrimitives.ReadUInt16LittleEndian( fields[14..] );
		if ( tag == Extensible && fields.Length >= 26 ) tag = BinaryPrimitives.ReadUInt16LittleEndian( fields[24..] );
		if ( channels == 0 ) throw new CompileException( "The wav file has no channels" );
		if ( tag == Adaptive ) return new Adpcm( format, data ).Source( rate );

		// Odd sizes are kept in whole bytes, at the top of them
		var width = align % channels == 0 && align / channels >= (bits + 7) / 8 ? align / channels : (bits + 7) / 8;
		if ( tag == Pcm ? width is < 1 or > 4 : tag != Float || width is not (4 or 8) )
			throw new CompileException( $"The wav file has {bits} bit samples in format {tag}. PCM, floats and Microsoft ADPCM can be compiled" );

		var frames = data.Length / (width * channels);
		data = data[..(frames * width * channels)];
		var original = tag == Pcm && width <= 2 && rate is > 0 and <= ushort.MaxValue ? new CompiledSound( width == 1 ? SoundEncoding.Pcm8 : SoundEncoding.Pcm16, rate, channels, frames, data ) : null;
		return new SoundSource( rate, channels, frames, original, () => Decode( data.Span, tag, width ) );
	}

	static Memory<byte> Join( List<Memory<byte>> parts )
	{
		if ( parts.Count == 1 ) return parts[0];
		var all = new byte[parts.Sum( x => x.Length )];
		var at = 0;
		foreach ( var part in parts )
		{
			part.CopyTo( all.AsMemory( at ) );
			at += part.Length;
		}
		return all;
	}

	static float[] Decode( ReadOnlySpan<byte> data, int tag, int size )
	{
		var result = new float[data.Length / size];
		switch ( size )
		{
			case 1:
				for ( var i = 0; i < result.Length; i++ ) result[i] = (data[i] - 128) / 128f;
				break;
			case 2:
				var shorts = MemoryMarshal.Cast<byte, short>( data );
				for ( var i = 0; i < result.Length; i++ ) result[i] = shorts[i] / 32768f;
				break;
			case 3:
				for ( var i = 0; i < result.Length; i++ ) result[i] = (data[i * 3] << 8 | data[i * 3 + 1] << 16 | data[i * 3 + 2] << 24) / 2147483648f;
				break;
			case 4 when tag == Pcm:
				var ints = MemoryMarshal.Cast<byte, int>( data );
				for ( var i = 0; i < result.Length; i++ ) result[i] = ints[i] / 2147483648f;
				break;
			case 4:
				var floats = MemoryMarshal.Cast<byte, float>( data );
				for ( var i = 0; i < result.Length; i++ ) result[i] = Sane( floats[i] );
				break;
			case 8:
				var doubles = MemoryMarshal.Cast<byte, double>( data );
				for ( var i = 0; i < result.Length; i++ ) result[i] = Sane( doubles[i] );
				break;
		}
		return result;
	}

	/// <summary>Silence for what can't have been meant as a sample.</summary>
	static float Sane( double value ) => Math.Abs( value ) < 1e6 ? (float)value : 0;
}
