using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

/// <summary>What sounds are changed and measured with.</summary>
[TestClass]
public class SoundLevelTest
{
	[TestMethod]
	[DataRow( 44100, 48000 )]
	[DataRow( 48000, 44100 )]
	[DataRow( 11025, 48000 )]
	[DataRow( 48000, 8000 )]
	[DataRow( 44101, 48000 )]
	public void ResamplingKeepsTones( int from, int to )
	{
		var frequency = Math.Min( from, to ) * .4;
		var frames = from / 4;
		var count = (int)((long)frames * to / from);
		var result = Resampler.Resample( SoundFiles.Tone( frequency, from, frames, 2 ), 2, from, to, count );
		var expected = SoundFiles.Tone( frequency, to, count, 2 );

		// Not at the ends, where the tone starts and stops
		var edge = to / 20 * 2;
		SoundFiles.Above( 80, SoundFiles.Closeness( expected.AsSpan( edge..^edge ), result.AsSpan( edge..^edge ) ) );
	}

	[TestMethod]
	public void ResamplingLeavesOutWhatDoesNotFit()
	{
		var result = Resampler.Resample( SoundFiles.Tone( 15000, 48000, 24000 ), 1, 48000, 16000, 8000 );
		SoundFiles.Below( 1e-4f, result[500..^500].Max( Math.Abs ) );
	}

	[TestMethod]
	public void ResamplingGoesOnFromALoopsStart()
	{
		// Six turns and then two more, which the loop repeats
		var tone = SoundFiles.Tone( 1000, 8000, 64 );
		var expected = SoundFiles.Tone( 1000, 8000, 160 );
		var result = Resampler.Resample( tone, 1, 8000, 8000, 160, loopStart: 48 );
		SoundFiles.Above( 100, SoundFiles.Closeness( expected, result ) );
		Assert.AreEqual( 0, Resampler.Resample( tone, 1, 8000, 8000, 160 )[64..].Max( Math.Abs ) );
	}

	[TestMethod]
	[DataRow( 48000, 1 )]
	[DataRow( 48000, 2 )]
	[DataRow( 44100, 1 )]
	[DataRow( 22050, 1 )]
	public void MeasuresLoudness( int rate, int channels )
	{
		// The standard has a tone this loud as -3.01 in one channel
		var sound = SoundFiles.Tone( 997, rate, rate * 2, channels, 1 );
		Assert.AreEqual( channels == 1 ? -3.01 : 0, Loudness.Measure( sound, channels, rate ), .1 );
	}

	[TestMethod]
	public void QuietPartsDoNotCountAsLoudness()
	{
		var sound = SoundFiles.Tone( 997, 48000, 96000 );
		float[] withQuiet = [.. sound, .. SoundFiles.Tone( 997, 48000, 200000, 1, .001 )];
		Assert.AreEqual( Loudness.Measure( sound, 1, 48000 ), Loudness.Measure( withQuiet, 1, 48000 ), .5 );
		SoundFiles.Below( -60f, Loudness.Measure( new float[48000], 1, 48000 ) );
		foreach ( var rate in new[] { 1, 100, 3000, 4000 } ) Assert.IsTrue( float.IsFinite( Loudness.Measure( sound, 1, rate ) ), $"At {rate} Hz" );
	}

	[TestMethod]
	public void TurnsDownByTheRatio()
	{
		// 20 dB over the threshold with a ratio of 4 leaves 5
		var sound = SoundFiles.Tone( 100, 48000, 48000, 2, .5 );
		new Compressor( Loudness.ToLevel( .5f ) - 20, 4, .001f, 1, 0, .005f ).Apply( sound, 2, 48000 );
		Assert.AreEqual( Loudness.ToLevel( .5f ) - 15, Loudness.ToLevel( sound[24000..].Max( Math.Abs ) ), .3 );
	}

	[TestMethod]
	public void LimitsBeforeAPeak()
	{
		var sound = SoundFiles.Tone( 100, 48000, 48000, 1, .2 );
		foreach ( var (i, value) in SoundFiles.Tone( 100, 48000, 4800, 1, 1.5 ).Index() ) sound[24000 + i] = value;
		new Compressor( -1, 1000, .0001f, .3f, 0, .005f ).Apply( sound, 1, 48000 );
		SoundFiles.Below( Loudness.ToGain( -1 ) + .02f, sound.Max( Math.Abs ) );
		Assert.AreEqual( .2, sound[..12000].Max( Math.Abs ), 1e-4 );
	}
}
