using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;

namespace Borealis.Source2.Sounds;

/// <summary>How a compiled sound's samples are stored (<c>vsound_format_t</c>).</summary>
public enum SoundEncoding : byte
{
	/// <summary>16-bit signed PCM, interleaved.</summary>
	Pcm16 = 0,

	/// <summary>8-bit PCM.</summary>
	Pcm8 = 1,

	/// <summary>An MP3 file.</summary>
	Mp3 = 2,

	/// <summary>Microsoft ADPCM.</summary>
	Adpcm = 3,

	/// <summary>Opus packets, with a seek table (resource version 5).</summary>
	Opus = 4,

	/// <summary>An Ogg Vorbis file (resource version 5).</summary>
	Vorbis = 5,
}

/// <summary>
/// A compiled sound (<c>.vsnd_c</c>): its <c>DATA</c> block's <c>VSoundOnDisk_t</c> as the sound system reads it on load
/// (<c>CVSoundTypeManager::AllocVSound</c>, older versions brought up to date as it does), and where its samples are.
/// The samples follow the resource header (<see cref="SamplesOffset"/>): PCM as is, or the encoded stream of the others.
/// </summary>
/// <remarks>
/// Resource versions 0 to 5. Each version's layout extends the one before: 0 has the packed sound info, loop start,
/// sample count, duration, a sentence offset nothing reads, the wave header and the streaming data size; 1 adds a seek
/// table; 2 an offset nothing reads; 4 the loop end, and sound info as rate, format and channels instead of version 3's
/// bit fields. 5 adds Opus and Vorbis, or stores the sound in a KV3 voice container in <c>CTRL</c>.
/// </remarks>
public sealed class SoundResource
{
	/// <summary>The newest resource version read.</summary>
	public const int MaxVersion = 5;

	/// <summary>Bytes of the <c>DATA</c> block's fixed part, by resource version.</summary>
	static readonly int[] DiskSizes = [32, 40, 44, 44, 48, 48];

	/// <summary>The resource's version (<c>m_nResourceVersion</c>).</summary>
	public int Version { get; private init; }

	/// <summary>Samples a second.</summary>
	public int Rate { get; private init; }

	/// <summary>How the samples are stored.</summary>
	public SoundEncoding Format { get; private init; }

	/// <summary>Channels, interleaved.</summary>
	public int Channels { get; private init; }

	/// <summary>The sample the loop starts at, or -1 when it doesn't loop.</summary>
	public int LoopStart { get; private init; }

	/// <summary>The sample the loop ends at, or 0 for the end of the sound.</summary>
	public int LoopEnd { get; private init; }

	/// <summary>Samples per channel.</summary>
	public int SampleCount { get; private init; }

	/// <summary>Length in seconds.</summary>
	public float Duration { get; private init; }

	/// <summary>The raw wave header the compiler kept (<c>m_pHeader</c>), often empty.</summary>
	public byte[] WaveHeader { get; private init; }

	/// <summary>
	/// The compressed stream's seek table (<c>m_nSeekTable</c>), empty for most. Opus keeps byte and sample offset pairs and
	/// an end sentinel (<c>opus_helpers.h</c>).
	/// </summary>
	public uint[] SeekTable { get; private init; }

	/// <summary>Where the samples start in the file: the end of the resource header.</summary>
	public int SamplesOffset { get; private init; }

	/// <summary>How many bytes of samples (<c>m_nStreamingDataSize</c>).</summary>
	public int SamplesSize { get; private init; }

	/// <summary>The stored samples, in the file's bytes.</summary>
	public ReadOnlyMemory<byte> Samples { get; private init; }

	/// <summary>Bits a sample (<c>BitsPerSample</c>): 8 for 8-bit PCM, 16 for everything else.</summary>
	public int BitsPerSample => Format == SoundEncoding.Pcm8 ? 8 : 16;

	/// <summary>Bytes a sample (<c>BytesPerSample</c>): 1 for ADPCM and 8-bit PCM, 2 for everything else.</summary>
	public int BytesPerSample => Format is SoundEncoding.Adpcm or SoundEncoding.Pcm8 ? 1 : 2;

	/// <summary>Bytes a sample of every channel (<c>m_sampleFrameSize</c>): 1 for ADPCM.</summary>
	public int SampleFrameSize => Format == SoundEncoding.Adpcm ? 1 : BytesPerSample * Channels;

	/// <summary>Read a whole compiled sound. A truncated or corrupt one throws <see cref="InvalidDataException"/>.</summary>
	public static SoundResource Read( byte[] data )
	{
		var resource = ResourceFile.Read( data );
		var version = resource.ResourceVersion;
		if ( version > MaxVersion ) throw new InvalidDataException( $"Sound resource version {version} isn't supported (0 to {MaxVersion})" );

		var (block, size) = resource.Find( "DATA" );
		if ( version == 5 && size == 0 && resource.Has( "CTRL" ) ) return ReadControl( resource );
		if ( size < DiskSizes[version] ) throw new InvalidDataException( $"Sound DATA block of {size} bytes, version {version} needs {DiskSizes[version]}" );
		var fields = data.AsSpan( block, size );

		var info = BinaryPrimitives.ReadUInt32LittleEndian( fields );
		var loopStart = BinaryPrimitives.ReadInt32LittleEndian( fields[4..] );
		var sampleCount = BinaryPrimitives.ReadUInt32LittleEndian( fields[8..] );
		var duration = BinaryPrimitives.ReadSingleLittleEndian( fields[12..] );
		var waveHeader = Array( fields, 20, 1, "wave header" );
		var samplesSize = BinaryPrimitives.ReadUInt32LittleEndian( fields[28..] );
		var seekTable = version >= 1 ? Array( fields, 32, 4, "seek table" ) : default;
		var loopEnd = version >= 4 ? BinaryPrimitives.ReadInt32LittleEndian( fields[44..] ) : 0;

		int rate, channels;
		SoundEncoding format;
		if ( version >= 4 )
		{
			rate = (int)(info & 0xFFFF);
			format = (SoundEncoding)(byte)(info >> 16);
			channels = (int)(info >> 24);
		}
		else
		{
			// soundinfoheaderV03_t: type 2 bits, bits per sample 5, channels 2, sample size 3, format 2, rate 17
			var type = info & 3;
			var bits = (info >> 2) & 31;
			channels = (int)((info >> 7) & 3);
			var waveFormat = (info >> 12) & 3;
			// Into the newer info's 16 bits, as the load does
			rate = (int)((info >> 14) & 0xFFFF);
			format = type switch
			{
				2 => SoundEncoding.Mp3,
				1 when waveFormat == 2 => SoundEncoding.Adpcm,
				1 when bits == 8 => SoundEncoding.Pcm8,
				_ => SoundEncoding.Pcm16,
			};

			// Looping MP3s came in version 3
			if ( format == SoundEncoding.Mp3 && version < 3 ) loopStart = -1;
		}

		if ( format > SoundEncoding.Vorbis ) throw new InvalidDataException( $"Sound format {(int)format} isn't known" );
		if ( sampleCount > int.MaxValue ) throw new InvalidDataException( $"Sound has {sampleCount} samples" );

		var samplesOffset = resource.HeaderSize;
		if ( samplesSize > int.MaxValue || (long)samplesOffset + samplesSize > data.Length )
			throw new InvalidDataException( $"Sound samples of {samplesSize} bytes at {samplesOffset} run past the file's {data.Length}" );

		var seek = new uint[seekTable.Length / 4];
		for ( int i = 0; i < seek.Length; i++ ) seek[i] = BinaryPrimitives.ReadUInt32LittleEndian( seekTable[(i * 4)..] );

		return new SoundResource
		{
			Version = version,
			Rate = rate,
			Format = format,
			Channels = channels,
			LoopStart = loopStart,
			LoopEnd = loopEnd,
			SampleCount = (int)sampleCount,
			Duration = duration,
			WaveHeader = waveHeader.ToArray(),
			SeekTable = seek,
			SamplesOffset = samplesOffset,
			SamplesSize = (int)samplesSize,
			Samples = data.AsMemory( samplesOffset, (int)samplesSize ),
		};
	}

	// Valve's version 5 uses a KV3 voice container instead of s&box's binary DATA layout.
	static SoundResource ReadControl( ResourceFile resource )
	{
		var control = ResourceFile.ReadObject( resource.Block( "CTRL" ) );
		if ( control.Get( "m_vSound" ) is not Dictionary<string, object> sound )
			throw new InvalidDataException( "Voice container has no embedded sound" );

		int Int( string key ) => (int)Kv.Number( sound.Get( key ) );
		var size = Int( "m_nStreamingSize" );
		var count = Int( "m_nSampleCount" );
		var rate = Int( "m_nRate" );
		var channels = Int( "m_nChannels" );
		if ( resource.HeaderSize < 16 || size <= 0 || size > resource.Data.Length - resource.HeaderSize || count <= 0
			|| rate is <= 0 or > ushort.MaxValue || channels is <= 0 or > byte.MaxValue )
			throw new InvalidDataException( "Invalid sound stream layout" );

		return new SoundResource
		{
			Version = resource.ResourceVersion,
			Format = sound.Get( "m_nFormat" ) switch
			{
				"PCM16" => SoundEncoding.Pcm16,
				"PCM8" => SoundEncoding.Pcm8,
				"MP3" => SoundEncoding.Mp3,
				_ => throw new InvalidDataException( "Unsupported voice container format" )
			},
			Rate = rate,
			Channels = channels,
			LoopStart = (int)Kv.Number( sound.Get( "m_nLoopStart" ), -1 ),
			LoopEnd = Int( "m_nLoopEnd" ),
			SampleCount = count,
			Duration = (float)Kv.Number( sound.Get( "m_flDuration" ), (double)count / rate ),
			WaveHeader = sound.Get( "m_encodedHeader" ) as byte[] ?? [],
			SeekTable = sound.Get( "m_nSeekTable" ) is object[] seek ? System.Array.ConvertAll( seek, x => (uint)Kv.Number( x ) ) : [],
			SamplesOffset = resource.HeaderSize,
			SamplesSize = size,
			Samples = resource.Data.AsMemory( resource.HeaderSize, size ),
		};
	}

	/// <summary>Read a compiled sound from disk.</summary>
	public static SoundResource Load( string path ) => Read( File.ReadAllBytes( path ) );

	/// <summary>
	/// A <c>CResourceArray</c> at <paramref name="field"/> in the block: an offset from the field itself (0 for none) and a
	/// count, its elements inside the block.
	/// </summary>
	static ReadOnlySpan<byte> Array( ReadOnlySpan<byte> block, int field, int elementSize, string name )
	{
		var offset = BinaryPrimitives.ReadInt32LittleEndian( block[field..] );
		var count = BinaryPrimitives.ReadUInt32LittleEndian( block[(field + 4)..] );
		if ( offset == 0 || count == 0 ) return default;

		var start = (long)field + offset;
		var bytes = (long)count * elementSize;
		if ( start < 0 || start + bytes > block.Length ) throw new InvalidDataException( $"Sound {name} of {count} at {start} runs past the DATA block" );
		return block.Slice( (int)start, (int)bytes );
	}
}
