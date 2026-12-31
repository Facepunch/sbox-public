using System.Buffers.Binary;
using Borealis.Source2.Sounds;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Microsoft's ADPCM: 4 bits a sample, as how far it is from what the last two suggest. The runtime plays it as it is.</summary>
sealed class Adpcm
{
	static ReadOnlySpan<short> Adaptation => [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];

	readonly ReadOnlyMemory<byte> format;
	readonly ReadOnlyMemory<byte> data;
	readonly int channels;
	readonly int blockSize;
	readonly int blockSamples;
	readonly int predictors;

	/// <param name="format">The wav file's format chunk, which has the predictors too.</param>
	public Adpcm( ReadOnlyMemory<byte> format, ReadOnlyMemory<byte> data )
	{
		this.format = format;
		this.data = data;
		var fields = format.Span;
		if ( fields.Length < 22 ) throw new CompileException( "The wav file's ADPCM format is incomplete" );
		channels = BinaryPrimitives.ReadUInt16LittleEndian( fields[2..] );
		blockSize = BinaryPrimitives.ReadUInt16LittleEndian( fields[12..] );
		int bits = BinaryPrimitives.ReadUInt16LittleEndian( fields[14..] );
		int more = BinaryPrimitives.ReadUInt16LittleEndian( fields[16..] );
		blockSamples = BinaryPrimitives.ReadUInt16LittleEndian( fields[18..] );
		predictors = BinaryPrimitives.ReadUInt16LittleEndian( fields[20..] );
		if ( channels is < 1 or > 2 || bits != 4 || blockSize < 7 * channels || blockSamples != Samples( blockSize )
			|| predictors is < 1 or > 256 || more < 4 + predictors * 4 || more > fields.Length - 18 )
			throw new CompileException( "The wav file's ADPCM format isn't valid" );
		if ( data.Length % blockSize is > 0 and var rest && rest < 7 * channels ) throw new CompileException( "The wav file's last ADPCM block is cut off" );

		// The runtime doesn't play a sound with a block like this either
		for ( var at = 0; at < data.Length; at += blockSize )
		{
			var block = data.Span[at..];
			for ( var channel = 0; channel < channels; channel++ )
			{
				if ( block[channel] >= predictors || BinaryPrimitives.ReadUInt16LittleEndian( block[(channels + channel * 2)..] ) == 0 )
					throw new CompileException( $"The wav file's ADPCM block {at / blockSize} isn't valid" );
			}
		}
	}

	/// <summary>Samples of each channel in a block. Its first two are in its header.</summary>
	int Samples( int size ) => 2 + (size - 7 * channels) * 2 / channels;

	int Frames => data.Length / blockSize * blockSamples + (data.Length % blockSize is > 0 and var rest ? Samples( rest ) : 0);

	public SoundSource Source( int rate )
	{
		var original = rate is > 0 and <= ushort.MaxValue ? new CompiledSound( SoundEncoding.Adpcm, rate, channels, Frames, data ) { Header = format.ToArray() } : null;
		return new SoundSource( rate, channels, Frames, original, Decode );
	}

	float[] Decode()
	{
		var result = new float[Frames * channels];
		Parallel.For( 0, (data.Length + blockSize - 1) / blockSize, block =>
		{
			var from = data.Span[(block * blockSize)..];
			var to = result.AsSpan( block * blockSamples * channels );
			from = from[..Math.Min( blockSize, from.Length )];
			for ( var channel = 0; channel < channels; channel++ ) DecodeBlock( from, channel, to );
		} );
		return result;
	}

	void DecodeBlock( ReadOnlySpan<byte> block, int channel, Span<float> result )
	{
		var predictor = format.Span[(22 + block[channel] * 4)..];
		var (weight1, weight2) = (BinaryPrimitives.ReadInt16LittleEndian( predictor ), BinaryPrimitives.ReadInt16LittleEndian( predictor[2..] ));
		int step = BinaryPrimitives.ReadUInt16LittleEndian( block[(channels + channel * 2)..] );
		int last = BinaryPrimitives.ReadInt16LittleEndian( block[(channels * 3 + channel * 2)..] );
		int older = BinaryPrimitives.ReadInt16LittleEndian( block[(channels * 5 + channel * 2)..] );
		result[channel] = older / 32768f;
		result[channels + channel] = last / 32768f;

		var nibbles = block[(7 * channels)..];
		for ( var i = channel; i < nibbles.Length * 2; i += channels )
		{
			var nibble = (nibbles[i >> 1] >> ((i & 1) == 0 ? 4 : 0)) & 15;
			var expected = ((long)last * weight1 + (long)older * weight2) / 256;
			older = last;
			last = (int)Math.Clamp( expected + (nibble < 8 ? nibble : nibble - 16) * (long)step, short.MinValue, short.MaxValue );
			step = (int)Math.Clamp( (long)Adaptation[nibble] * step / 256, 16, int.MaxValue );
			result[2 * channels + i] = last / 32768f;
		}
	}
}
