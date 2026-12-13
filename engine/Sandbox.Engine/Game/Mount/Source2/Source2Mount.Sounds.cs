using Borealis.Source2.Sounds;
using System.Buffers.Binary;
using System.IO;

namespace Sandbox.Mounting;

public abstract partial class Source2Mount
{
	sealed class SoundAsset( Content content, string file ) : ResourceLoader<Source2Mount>
	{
		protected override object Load()
		{
			if ( Application.IsHeadless || content.Read( file ) is not { } bytes ) return null;
			return ReadSound( Path, bytes );
		}
	}

	internal static SoundFile ReadSound( string path, byte[] bytes )
	{
		ThreadSafe.AssertIsMainThread();

		// Mixer graphs and procedural voice containers share the extension but have no sample stream.
		if ( BinaryPrimitives.TryReadUInt32LittleEndian( bytes, out var headerSize ) && headerSize == bytes.Length ) return null;

		var sound = SoundResource.Read( bytes );
		if ( sound.Rate <= 0 || sound.Channels <= 0 || sound.SampleCount <= 0 ) throw new InvalidDataException( "Invalid sound layout" );

		if ( sound.Format == SoundEncoding.Opus ) return ReadOpus( path, sound );

		// ADPCM stores the compressed byte count instead of the decoded frame count.
		if ( sound.Format == SoundEncoding.Adpcm )
		{
			if ( sound.WaveHeader.Length < 4 || BinaryPrimitives.ReadUInt16LittleEndian( sound.WaveHeader.AsSpan( 2 ) ) != sound.Channels )
				throw new InvalidDataException( "ADPCM channel count does not match the sound" );

			var (pcm, frames) = SoundData.DecodeAdpcm( sound.WaveHeader, sound.Samples.Span, null );
			return SoundFile.Create( path, pcm, sound.Channels, (uint)sound.Rate, (int)SoundFormat.PCM16,
				frames, frames / (float)sound.Rate, sound.LoopStart, sound.LoopEnd );
		}

		return SoundFile.Create( path, sound.Samples.Span, sound.Channels, (uint)sound.Rate, (int)sound.Format,
			(uint)sound.SampleCount, sound.Duration, sound.LoopStart, sound.LoopEnd );
	}

	static SoundFile ReadOpus( string path, SoundResource sound )
	{
		// Each pair is a byte offset and a frame offset. The last pair marks the end.
		var seek = sound.SeekTable;
		int count = seek.Length / 2 - 1;
		if ( count is < 1 or > SoundFile.MaxOpusPackets || seek.Length % 2 != 0 || seek[0] != 0 || seek[^2] != sound.SamplesSize )
			throw new InvalidDataException( "Invalid Opus seek table" );

		if ( !BinaryPrimitives.TryReadInt32LittleEndian( sound.WaveHeader, out var skip ) || skip < 0 )
			throw new InvalidDataException( "Invalid Opus pre-skip" );

		var packets = new ReadOnlyMemory<byte>[count];
		for ( int i = 0; i < packets.Length; i++ )
		{
			var start = seek[i * 2];
			var end = seek[i * 2 + 2];
			if ( end <= start || end > sound.SamplesSize ) throw new InvalidDataException( "Invalid Opus packet range" );
			packets[i] = sound.Samples.Slice( (int)start, (int)(end - start) );
		}

		var options = new SoundFile.PcmOptions
		{
			Channels = sound.Channels,
			Rate = (uint)sound.Rate,
			LoopStart = sound.LoopStart,
			LoopEnd = sound.LoopEnd
		};
		return SoundFile.FromOpusPackets( path, packets, options, skip, sound.SampleCount );
	}
}
