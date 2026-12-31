using System.Globalization;
using System.Text.Json;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>How a sound is compiled, from the .meta beside its source. Times are in seconds unless they say otherwise, and levels in dB.</summary>
sealed record SoundSettings
{
	public bool Loop { get; init; }
	public float LoopStart { get; init; }

	/// <summary>Where the loop goes back from. 0 is the end of the sound.</summary>
	public float LoopEnd { get; init; }

	public bool ForceMono { get; init; }
	public bool TrimSilence { get; init; }
	public float TrimThreshold { get; init; } = -60;

	/// <summary>Milliseconds of silence that trimming leaves.</summary>
	public float TrimPad { get; init; }

	public float Gain { get; init; }

	/// <summary>Samples a second, or 0 for as many as the source has.</summary>
	public int Rate { get; init; }

	public bool Compress { get; init; } = true;

	/// <summary>Kilobits a second for stereo. Mono gets half.</summary>
	public int Bitrate { get; init; } = 192;

	public bool Normalize { get; init; }

	/// <summary>What normalizing makes the loudness, in LUFS.</summary>
	public float Level { get; init; } = -16;

	public bool RemoveOffset { get; init; }

	/// <summary>What squashes loud parts when normalizing makes a sound louder. Does nothing with a ratio of 1.</summary>
	public Compressor Compressor { get; init; } = new( -3, 1, .05f, .1f, 1, .005f );

	/// <summary>What keeps peaks from clipping then.</summary>
	public Compressor Limiter { get; init; } = new( -1, 1000, .0001f, .3f, 0, .005f );

	/// <summary>Mouth shapes and spoken words over time, as they go in the compiled sound. Null if there are none.</summary>
	public byte[] Visemes { get; init; }

	public byte[] Subtitles { get; init; }

	/// <summary>Reads a .meta file. Values of the wrong type that say the same thing are fine, as when edited by hand.</summary>
	public static SoundSettings Read( string text )
	{
		using var document = JsonDocument.Parse( text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
		var root = document.RootElement;
		if ( root.ValueKind != JsonValueKind.Object ) throw new JsonException( "It isn't an object" );

		var defaults = new SoundSettings();
		const float Milliseconds = .001f;
		return new SoundSettings
		{
			Loop = Flag( root, "loop", false ),
			LoopStart = Number( root, "start", 0 ),
			LoopEnd = Number( root, "end", 0 ),
			ForceMono = Flag( root, "forceMono", false ),
			TrimSilence = Flag( root, "trimSilence", false ),
			TrimThreshold = Number( root, "trimThreshold", defaults.TrimThreshold ),
			TrimPad = Number( root, "trimPadMS", 0 ),
			Gain = Number( root, "gain", 0 ),
			Rate = Math.Clamp( Whole( root, "rate", 0 ), 0, Opus.OpusEncoder.Rate ),
			Compress = Flag( root, "compress", true ),
			Bitrate = Whole( root, "bitrate", defaults.Bitrate ),
			Normalize = Flag( root, "normalize", false ),
			Level = Number( root, "level", defaults.Level ),
			RemoveOffset = Flag( root, "removeDC", false ),
			Compressor = new Compressor(
				defaults.Limiter.Threshold - Number( root, "compressorHeadroom", 2 ),
				Number( root, "compressorRatio", 1 ),
				Number( root, "compressorAttackMS", 50 ) * Milliseconds,
				Number( root, "compressorReleaseMS", 100 ) * Milliseconds,
				defaults.Compressor.Knee,
				Number( root, "compressorLookaheadMS", 5 ) * Milliseconds ),
			Limiter = defaults.Limiter with
			{
				Attack = Number( root, "limiterAttackMS", .1f ) * Milliseconds,
				Release = Number( root, "limiterReleaseMS", 300 ) * Milliseconds,
				Lookahead = Number( root, "limiterLookaheadMS", 5 ) * Milliseconds,
			},
			Visemes = List( root, "visemes" ),
			Subtitles = List( root, "subtitles" ),
		};
	}

	static bool Flag( JsonElement root, string name, bool fallback )
	{
		if ( !root.TryGetProperty( name, out var value ) ) return fallback;
		return value.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.String when bool.TryParse( value.GetString(), out var flag ) => flag,
			_ => Number( value, fallback ? 1 : 0 ) != 0,
		};
	}

	static float Number( JsonElement root, string name, float fallback ) =>
		root.TryGetProperty( name, out var value ) ? (float)Number( value, fallback ) : fallback;

	static int Whole( JsonElement root, string name, int fallback ) =>
		root.TryGetProperty( name, out var value ) ? (int)Math.Clamp( Number( value, fallback ), int.MinValue, int.MaxValue ) : fallback;

	static double Number( JsonElement value, double fallback )
	{
		var number = value.ValueKind switch
		{
			JsonValueKind.Number => value.GetDouble(),
			JsonValueKind.True => 1,
			JsonValueKind.False => 0,
			JsonValueKind.String when double.TryParse( value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed ) => parsed,
			_ => fallback,
		};
		return float.IsFinite( (float)number ) ? number : fallback;
	}

	static byte[] List( JsonElement root, string name )
	{
		if ( !root.TryGetProperty( name, out var value ) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0 ) return null;
		return JsonSerializer.SerializeToUtf8Bytes( value );
	}
}
