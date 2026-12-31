using Borealis.Source2.Sounds;
using System.Buffers.Binary;
using System.IO;

namespace Sandbox.Mounting;

/// <summary>Decode compiled audio with the engine mixer codecs.</summary>
public sealed class CompiledSound
{
	readonly SoundResource sound;

	// Compiled loop ends are inclusive. Runtime clips use an exclusive end.
	int LoopEnd => sound.LoopEnd is > 0 and < int.MaxValue ? sound.LoopEnd + 1 : 0;

	CompiledSound( byte[] bytes )
	{
		sound = SoundResource.Read( bytes );
		if ( sound.Rate <= 0 || sound.Channels <= 0 || sound.SampleCount <= 0 ) throw new InvalidDataException( "Invalid sound layout" );
	}

	public static CompiledSound Read( byte[] bytes ) => new( bytes );
	public SoundFormat Format => (SoundFormat)sound.Format;
	public ReadOnlySpan<byte> WaveHeader => sound.WaveHeader;
	public ReadOnlySpan<uint> SeekTable => sound.SeekTable;
	public ReadOnlyMemory<byte> Samples => sound.Samples;
	public const int MaxOpusPackets = SoundFile.MaxOpusPackets;

	/// <summary>Publish a continuous stream, retaining its authored loop points.</summary>
	public SoundFile Create( string path )
	{
		ThreadSafe.AssertIsMainThread();
		if ( sound.Format == SoundEncoding.Opus )
			throw new InvalidOperationException( "Use CreateFromOpusPackets for a packetized Opus stream." );

		// ADPCM stores the compressed byte count instead of the decoded frame count.
		if ( sound.Format == SoundEncoding.Adpcm )
		{
			if ( sound.WaveHeader.Length < 4 || BinaryPrimitives.ReadUInt16LittleEndian( sound.WaveHeader.AsSpan( 2 ) ) != sound.Channels )
				throw new InvalidDataException( "ADPCM channel count does not match the sound" );

			var (pcm, frames) = SoundData.DecodeAdpcm( sound.WaveHeader, sound.Samples.Span, null );
			return SoundFile.Create( path, pcm, sound.Channels, (uint)sound.Rate, (int)SoundFormat.PCM16,
				frames, frames / (float)sound.Rate, sound.LoopStart, LoopEnd );
		}

		return SoundFile.Create( path, sound.Samples.Span, sound.Channels, (uint)sound.Rate, (int)sound.Format,
			(uint)sound.SampleCount, sound.Duration, sound.LoopStart, LoopEnd );
	}

	/// <summary>Decode packetized audio using the source rate, frame count and loop points.</summary>
	public SoundFile CreateFromOpusPackets( string path, IReadOnlyList<ReadOnlyMemory<byte>> packets, int preSkip )
	{
		if ( sound.Format != SoundEncoding.Opus )
			throw new InvalidOperationException( "This sound is not an Opus stream." );

		var options = new SoundFile.PcmOptions
		{
			Channels = sound.Channels,
			Rate = (uint)sound.Rate,
			LoopStart = sound.LoopStart,
			LoopEnd = LoopEnd
		};
		return SoundFile.FromOpusPackets( path, packets, options, preSkip, sound.SampleCount );
	}
}
