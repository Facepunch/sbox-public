using System.Runtime.InteropServices;
using System.Text;
using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

[TestClass]
public class SoundCompilerTest
{
	const int Rate = 16000;

	static readonly SoundCompiler compiler = new();

	static readonly float[] tone = SoundFiles.Tone( 440, Rate, 8000 );

	static SoundResource Build( byte[] file, string meta = null, string name = "sounds/a.wav" )
	{
		using var content = new TestContent();
		if ( meta is not null ) content.Write( name + ".meta", meta );
		return SoundResource.Read( content.Build( content.Write( name, file ), compiler ).Data );
	}

	static SoundResource Build( float[] samples, string meta, int channels = 1 ) => Build( SoundFiles.Wav( samples, Rate, channels ), meta );

	/// <summary>Samples of a sound that isn't compressed.</summary>
	static float[] Samples( SoundResource sound )
	{
		Assert.AreEqual( SoundEncoding.Pcm16, sound.Format );
		return [.. MemoryMarshal.Cast<byte, short>( sound.Samples.Span ).ToArray().Select( x => x / 32768f )];
	}

	static float[] Play( SoundResource sound ) => sound.Format == SoundEncoding.Pcm16 ? Samples( sound ) : Sandbox.AssetCompiler.Sounds.Opus.OpusSound.Decode(
		new CompiledSound( sound.Format, sound.Rate, sound.Channels, sound.SampleCount, sound.Samples ) { Header = sound.WaveHeader, SeekTable = sound.SeekTable } );

	[TestMethod]
	public void CompressesSamples()
	{
		var sound = Build( tone, null );
		Assert.AreEqual( (5, SoundEncoding.Opus, 48000, 1, 24000), (sound.Version, sound.Format, sound.Rate, sound.Channels, sound.SampleCount) );
		Assert.AreEqual( .5f, sound.Duration );
		Assert.AreEqual( (-1, 0), (sound.LoopStart, sound.LoopEnd) );
		SoundFiles.Below( tone.Length * 2, sound.SamplesSize );
		SoundFiles.Above( 25, SoundFiles.Closeness( SoundFiles.Tone( 440, 48000, 24000 ).AsSpan( 2000..^2000 ), Play( sound ).AsSpan( 2000..^2000 ) ) );
	}

	[TestMethod]
	public void KeepsSamplesThatWouldNotGetSmaller()
	{
		var sound = Build( tone[..100], null );
		Assert.AreEqual( (4, SoundEncoding.Pcm16, Rate, 100, 200), (sound.Version, sound.Format, sound.Rate, sound.SampleCount, sound.SamplesSize) );
	}

	[TestMethod]
	public void KeepsSamplesAsTheyAre()
	{
		const string Meta = """{ "compress": false }""";
		var file = SoundFiles.Whole( tone, 2 );
		Assert.IsTrue( Build( SoundFiles.Wav( file, Rate, 1, 16 ), Meta ).Samples.Span.SequenceEqual( file ) );

		var small = SoundFiles.Whole( tone, 1 );
		var sound = Build( SoundFiles.Wav( small, Rate, 1, 8 ), Meta );
		Assert.AreEqual( SoundEncoding.Pcm8, sound.Format );
		Assert.IsTrue( sound.Samples.Span.SequenceEqual( small ) );

		// The runtime has nothing larger
		Assert.IsTrue( Build( SoundFiles.Wav( SoundFiles.Whole( tone, 3 ), Rate, 1, 24 ), Meta ).Samples.Span.SequenceEqual( file ) );
	}

	[TestMethod]
	public void StoresMoreThanTwoChannelsAsSamples()
	{
		var sound = Build( SoundFiles.Tone( 440, Rate, 2000, 6 ), null, 6 );
		Assert.AreEqual( (SoundEncoding.Pcm16, 6, 2000), (sound.Format, sound.Channels, sound.SampleCount) );
		Assert.AreEqual( SoundEncoding.Opus, Build( SoundFiles.Tone( 440, Rate, 8000, 6 ), """{ "forceMono": true }""", 6 ).Format );
	}

	[TestMethod]
	public void SpendsTheBitrate()
	{
		var noise = SoundFiles.Noise( 32000 );
		int Size( int bitrate ) => Build( SoundFiles.Wav( noise, 48000, 2 ), $$"""{ "bitrate": {{bitrate}} }""" ).SamplesSize;
		var (least, usual, high) = (Size( 1 ), Size( 192 ), Size( 384 ));
		Assert.AreEqual( 48, least * 8 * 3 / 1000, 10 );
		Assert.AreEqual( 192, usual * 8 * 3 / 1000, 30 );
		Assert.AreEqual( 384, high * 8 * 3 / 1000, 60 );
	}

	[TestMethod]
	public void Loops()
	{
		var sound = Build( tone, """{ "compress": false, "loop": true, "start": 0.1, "end": 0.4 }""" );
		Assert.AreEqual( (1600, 6400), (sound.LoopStart, sound.LoopEnd) );
		Assert.AreEqual( (0, 0), Loop( Build( tone, """{ "compress": false, "loop": true }""" ) ) );
		Assert.AreEqual( (-1, 0), Loop( Build( tone, """{ "compress": false, "start": 0.1, "end": 0.4 }""" ) ) );
		Assert.AreEqual( (7999, 7999), Loop( Build( tone, """{ "compress": false, "loop": true, "start": 7, "end": 9 }""" ) ) );

		// Compressed sounds have 3 samples for each of these
		var compressed = Loop( Build( tone, """{ "loop": true, "start": 0.1, "end": 0.4 }""" ) );
		Assert.AreEqual( 4800, compressed.Start );
		Assert.AreEqual( 19200, compressed.End, 3 );

		static (int Start, int End) Loop( SoundResource x ) => (x.LoopStart, x.LoopEnd);
	}

	[TestMethod]
	public void ChangesTheRate()
	{
		var sound = Build( tone, """{ "compress": false, "rate": 8000 }""" );
		Assert.AreEqual( (8000, 4000), (sound.Rate, sound.SampleCount) );
		Assert.AreEqual( .5, SoundFiles.Level( Samples( sound ), 440, 8000 ), .01 );
		Assert.AreEqual( 48000, Build( SoundFiles.Wav( tone, 96000 ), """{ "compress": false }""" ).Rate, "The most there can be" );
	}

	[TestMethod]
	public void MixesToOneChannel()
	{
		// A quarter turn apart
		var sound = Build( SoundFiles.Tone( 440, Rate, 4000, 2 ), """{ "compress": false, "forceMono": true }""", 2 );
		Assert.AreEqual( (1, 4000), (sound.Channels, sound.SampleCount) );
		Assert.AreEqual( .5 * Math.Sqrt( .5 ), SoundFiles.Level( Samples( sound ), 440, Rate ), .001 );
	}

	[TestMethod]
	public void TrimsSilence()
	{
		float[] padded = [.. new float[500], .. Enumerable.Repeat( .5f, 1000 ), .. new float[700]];
		Assert.AreEqual( 1000, Build( padded, """{ "compress": false, "trimSilence": true }""" ).SampleCount );
		Assert.AreEqual( 1320, Build( padded, """{ "compress": false, "trimSilence": true, "trimPadMS": 10 }""" ).SampleCount );
		Assert.AreEqual( 2200, Build( padded, """{ "compress": false, "trimSilence": true, "trimThreshold": -3 }""" ).SampleCount, "All of it is quieter than that" );
	}

	[TestMethod]
	public void ChangesTheLevel()
	{
		var louder = Samples( Build( tone, """{ "compress": false, "gain": -6.0206 }""" ) );
		Assert.AreEqual( .25, louder.Max( Math.Abs ), .001 );

		var clipped = Samples( Build( tone, """{ "compress": false, "gain": 20 }""" ) );
		Assert.AreEqual( 32767 / 32768f, clipped.Max() );
		Assert.AreEqual( -1, clipped.Min() );
	}

	[TestMethod]
	public void Normalizes()
	{
		var quiet = SoundFiles.Tone( 1000, 48000, 48000, 1, .01 );
		float[] Make( string more ) => Samples( Build( SoundFiles.Wav( quiet, 48000 ), $$"""{ "compress": false, "normalize": true{{more}} }""" ) );
		Assert.AreEqual( -16, Loudness.Measure( Make( "" ), 1, 48000 ), .1 );
		Assert.AreEqual( -24, Loudness.Measure( Make( """, "level": -24 """ ), 1, 48000 ), .1 );

		// The limiter has the last word
		var loud = Make( """, "level": 0 """ );
		SoundFiles.Below( Loudness.ToGain( -1 ) + .03f, loud.Max( Math.Abs ) );
	}

	[TestMethod]
	public void RemovesAnOffset()
	{
		var shifted = tone.Select( x => x * .2f + .3f ).ToArray();
		var centred = Samples( Build( shifted, """{ "compress": false, "normalize": true, "removeDC": true }""" ) );
		Assert.AreEqual( 0, centred.Average(), .001 );
	}

	[TestMethod]
	public void StoresVisemesAndSubtitles()
	{
		using var content = new TestContent();
		content.Write( "a.wav.meta", """{ "visemes": [ { "Name": "ah", "Start": 0.5 } ], "subtitles": [ { "Text": "Héllo" } ] }""" );
		var resource = content.Build( content.Write( "a.wav", SoundFiles.Wav( tone, Rate ) ), compiler );
		Assert.AreEqual( """[{"Name":"ah","Start":0.5}]""", Encoding.UTF8.GetString( resource.Block( "LIPS" ) ).Replace( " ", "" ) );
		StringAssert.Contains( System.Text.Json.JsonDocument.Parse( resource.Block( "SUBT" ).ToArray() ).RootElement[0].GetProperty( "Text" ).GetString(), "Héllo" );

		content.Write( "b.wav.meta", """{ "visemes": [], "loop": true }""" );
		Assert.IsFalse( content.Build( content.Write( "b.wav", SoundFiles.Wav( tone, Rate ) ), compiler ).Has( "LIPS" ) );
	}

	[TestMethod]
	public void CompilesWhatIsBesideAName()
	{
		using var content = new TestContent();
		var name = content.Write( "sounds/a.vsnd", "" );
		Assert.IsTrue( content.Compile( name, null, compiler ).Failed );

		content.Write( "sounds/a.wav", SoundFiles.Wav( tone, Rate ) );
		content.Write( "sounds/a.wav.meta", """{ "compress": false }""" );
		Assert.AreEqual( SoundEncoding.Pcm16, SoundResource.Read( content.Build( name, compiler ).Data ).Format );
	}

	[TestMethod]
	public void WarnsOfSettingsItCannotRead()
	{
		using var content = new TestContent();
		content.Write( "a.wav.meta", "{ loop" );
		var session = content.Compile( content.Write( "a.wav", SoundFiles.Wav( tone, Rate ) ), null, compiler );
		Assert.IsFalse( session.Failed );
		Assert.AreEqual( CompileSeverity.Warning, session.Messages.Single().Severity );
		StringAssert.Contains( session.Messages[0].Text, "a.wav.meta" );
	}

	[TestMethod]
	public void SettingsCanBeWrittenAsText()
	{
		var settings = SoundSettings.Read( """{ "loop": "true", "compress": 0, "bitrate": "96", "start": "1.5", "end": null, "gain": "loud" }""" );
		Assert.AreEqual( (true, false, 96, 1.5f, 0f, 0f), (settings.Loop, settings.Compress, settings.Bitrate, settings.LoopStart, settings.LoopEnd, settings.Gain) );
	}

	[TestMethod]
	public void FailsOnWhatIsNotASound()
	{
		using var content = new TestContent();
		foreach ( var extension in new[] { "wav", "mp3", "ogg", "flac", "opus" } )
		{
			var session = content.Compile( content.Write( $"{extension}.{extension}", "This isn't a sound at all" ), null, compiler );
			Assert.IsTrue( session.Failed );
			Assert.AreEqual( CompileSeverity.Error, session.Messages.Single().Severity );
			Assert.AreEqual( 0, session.Outputs.Count );
		}
	}

	[TestMethod]
	public void ListsTheSettingsAsAnInput()
	{
		using var content = new TestContent();
		var session = content.Compile( content.Write( "a.wav", SoundFiles.Wav( tone, Rate ) ), null, compiler );
		Assert.IsTrue( session.Outputs[^1].InputPaths.Any( x => x.EndsWith( "a.wav.meta" ) ), "It's compiled again when there is one" );
	}
}
