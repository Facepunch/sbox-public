using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler.Sounds.Flac;
using Sandbox.AssetCompiler.Sounds.Mp3;
using Sandbox.AssetCompiler.Sounds.Ogg;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>A sound as the runtime plays it. Its loop is off when it starts at -1, and ends on its last sample when that's 0.</summary>
sealed record CompiledSound( SoundEncoding Encoding, int Rate, int Channels, int Frames, ReadOnlyMemory<byte> Data )
{
	public float Duration { get; init; } = (float)((double)Frames / Rate);
	public int LoopStart { get; init; } = -1;
	public int LoopEnd { get; init; }

	/// <summary>What a decoder needs to know besides.</summary>
	public byte[] Header { get; init; } = [];

	/// <summary>Where packets start in the data, and in the sound.</summary>
	public uint[] SeekTable { get; init; } = [];
}

/// <summary>A source file.</summary>
/// <param name="Frames">Samples in each channel.</param>
/// <param name="Original">The sound as it is, or null if the runtime can't play that.</param>
/// <param name="Decode">Its samples from -1 to 1, with the channels of each together.</param>
sealed record SoundSource( int Rate, int Channels, int Frames, CompiledSound Original, Func<float[]> Decode )
{
	const int MostChannels = 8;

	/// <summary>Rates beyond this are a damaged file's.</summary>
	const int MostRate = 1_000_000;

	public static SoundSource Read( byte[] file, string extension )
	{
		if ( file.Length == 0 ) throw new CompileException( "The file is empty" );
		var sound = extension.TrimStart( '.' ).ToLowerInvariant() switch
		{
			"wav" => WaveFile.Read( file ),
			"mp3" => Mp3File.Read( file ),
			"ogg" or "opus" => OggSound.Read( file ),
			"flac" => FlacFile.Read( file ),
			var other => throw new CompileException( $"Can't read {other} sounds" ),
		};
		if ( sound.Channels is < 1 or > MostChannels ) throw new CompileException( $"It has {sound.Channels} channels. Sounds can have 1 to {MostChannels}" );
		if ( sound.Rate is < 1 or > MostRate ) throw new CompileException( $"It has {(uint)sound.Rate} samples a second" );
		return sound.Frames > 0 ? sound : throw new CompileException( "There's no sound in it" );
	}

	/// <summary>How many bytes an ID3 tag at the start of a file has.</summary>
	public static int TagBytes( ReadOnlySpan<byte> data )
	{
		if ( data.Length < 10 || !data.StartsWith( "ID3"u8 ) || data[3] == 0xff || data[4] == 0xff ) return 0;
		if ( data[6..10].ContainsAnyInRange( (byte)0x80, (byte)0xff ) ) return 0;
		return Math.Min( data.Length, 10 + (data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9]) );
	}
}
