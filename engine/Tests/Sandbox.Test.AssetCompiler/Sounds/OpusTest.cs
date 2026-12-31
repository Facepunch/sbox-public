using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;
using Sandbox.AssetCompiler.Sounds.Opus;

namespace TestAssetCompiler;

[TestClass]
public class OpusTest
{
	const int Rate = OpusEncoder.Rate;

	static ReadOnlyMemory<byte>[] Encode( float[] samples, int channels, int kilobits )
	{
		// What comes after the sound is silence
		var padded = new float[samples.Length + (OpusEncoder.Delay + OpusEncoder.FrameSamples) * channels];
		samples.CopyTo( padded, 0 );
		return [.. OpusEncoder.Encode( padded, channels, samples.Length / channels, kilobits * 1000 ).Select( x => (ReadOnlyMemory<byte>)x )];
	}

	static float[] Decode( ReadOnlySpan<ReadOnlyMemory<byte>> packets, int channels, int frames ) =>
		OpusSound.Decode( OpusSound.Create( packets, channels, frames, OpusEncoder.Delay, 0 ) );

	[TestMethod]
	[DataRow( 1, 48, 20 )]
	[DataRow( 1, 96, 30 )]
	[DataRow( 2, 96, 20 )]
	[DataRow( 2, 192, 30 )]
	[DataRow( 2, 510, 40 )]
	public void PlaysWhatWasEncoded( int channels, int kilobits, double closeness )
	{
		var sound = SoundFiles.Tone( 1000, Rate, 20000, channels, .3 );
		foreach ( var (i, value) in SoundFiles.Tone( 5230, Rate, 20000, channels, .1 ).Index() ) sound[i] += value;
		var actual = SoundFiles.Closeness( sound, Decode( Encode( sound, channels, kilobits ), channels, 20000 ) );
		SoundFiles.Above( closeness, actual );
	}

	[TestMethod]
	[DataRow( 1, 48 )]
	[DataRow( 1, 128 )]
	[DataRow( 2, 192 )]
	[DataRow( 2, 320 )]
	[DataRow( 2, 510 )]
	public void TakesAsMuchSpaceAsAskedFor( int channels, int kilobits )
	{
		var packets = Encode( SoundFiles.Noise( Rate * channels ), channels, kilobits );
		Assert.AreEqual( kilobits, packets.Sum( x => x.Length ) * 8 / 1000.0, kilobits * .15 );
	}

	[TestMethod]
	public void KeepsSuddenSoundsInPlace()
	{
		var sound = new float[Rate / 4];
		SoundFiles.Noise( 200 ).CopyTo( sound, 6000 );
		var decoded = Decode( Encode( sound, 1, 96 ), 1, sound.Length );

		var (before, during) = (decoded[..5700].Max( Math.Abs ), decoded[6000..6200].Max( Math.Abs ));
		SoundFiles.Above( .3f, during );
		SoundFiles.Below( during / 30, before );
	}

	[TestMethod]
	public void SilenceTakesNextToNothing()
	{
		var packets = Encode( new float[Rate], 1, 96 );
		SoundFiles.Below( 500, packets.Sum( x => x.Length ) );
		Assert.IsTrue( Decode( packets, 1, Rate ).All( x => Math.Abs( x ) < 1e-4 ) );
	}

	// A tone of 440 Hz with a level of .5, in the modes for speech, which the encoder here doesn't use
	static readonly string[] speech =
	[
		"UMIrFqsI6p4BPuAqAOPpC5904cAsVhgDjUyc1bxdVg4NWEeGMvBmC/uqfcaRiQDkgUcATkP1hEoq7ARjT7bN6ugqZU3tci1l92rluPTWgA==",
		"UNTLkLGrvMuIg3Z7k733SH7r9Jt6jpki7piyeFB/edBercFkC+o63KFHU2wqtovqXxSf8bIa6CmR2r2GXqTQjvYwbChQAn0djA==",
		"UNTLr8Hkqz5ncQllt5FUQmECupqc3eW6y6j3NGJKsG+CtAgzbU3vU9TEX2LXxp3US22v1JoXe0A=",
		"UNTLr8Hkqz5es4cUlMAGTwEd3uASt9qKZrORC/8NkY0vpcwMkrRqt870I4s5mqaP2eig",
		"UNTHM/XxBeWOVsGuITUZixVUN9+EnSydnk3HnrrsmMclND/dYAKCmMZHZXd2HgNiWqZgnx15ZshQ56A=",
	];

	static readonly string[] speechAndMore =
	[
		"eIMQrVaj4dgAAAi1WVGj+bFWROIgVN0xckXdQH3Wrg6cj/EQ/6NlWwdB1NQzKoRQITJSSRAZPyRZum8Wzp8tD1eNjKdng20MTdEPPd6UyrW0YRMREoe18SUbhzVG+ukA7S3QS78xiOUzXQ==",
		"eKp+10GOwVnX8SEZcERz/QfxSuLFVR3zLj7NN/S4kuXjDq1JLduWarQilxfhDNrBHwpSOI6JgxcUO/Gwzq/0RNmeXfSKGMTkzA==",
		"eKFC7BBZ0maJ74vLCjOLh0m+dVD/3q/nWEjTekAjjo0fMOicrfkANW4zEe9kWUibj6oZsyHK0xli0XvHcF+ZOhMDAl0l/RslNFU=",
		"eKDeFrhIjd2Vph7P5dMUHuFHVj0mdkpf4JcGzJ6r4pTDbGDgOYA20X0rJW4UXe+RnzoU83IaC59kIRLZ4+T1+9RMgVU=",
		"eJ/6jAm0IAj/+r4UU7R5chARgac94iJOvdMyu5VAYpVcCah11/3ep3g4i+WQptglyS0NJoVMo06meQBFDq1Ne0DLtePq81ZQntX9sY/XSpvU",
		"eJ/6jBBZ0mbN/5qMNfsYw4YtBTfcx/TQsoVjnVwEfHyjuPUIWO8uHiCq3Ow1xAU9DsUU9tJ9qgHp3PyyZnP4wyTJojcIVQ==",
	];

	[TestMethod]
	[DataRow( false, 1920 )]
	[DataRow( true, 960 )]
	public void PlaysSpeechModes( bool wide, int samples )
	{
		var packets = (wide ? speechAndMore : speech).Select( x => (ReadOnlyMemory<byte>)Convert.FromBase64String( x ) ).ToArray();
		var decoded = Decode( packets, 1, packets.Length * samples - OpusEncoder.Delay );

		// Once it has got going
		var settled = decoded[1500..];
		Assert.AreEqual( .5, SoundFiles.Level( settled, 440, Rate ), .05 );
		foreach ( var other in new[] { 880, 1320, 3000, 9000 } ) SoundFiles.Below( .02, SoundFiles.Level( settled, other, Rate ) );
	}

	static byte[] Header( int channels, int skip, int gain, int mapping = 0 ) =>
		[.. "OpusHead"u8, 1, (byte)channels, .. SoundFiles.Bytes( (short)skip ), .. SoundFiles.Bytes( 44100 ), .. SoundFiles.Bytes( (short)gain ), (byte)mapping];

	static readonly byte[] tags = [.. "OpusTags"u8, .. new byte[8]];

	static byte[] Ogg( byte[] header, IEnumerable<ReadOnlyMemory<byte>> packets, int cut = 0, int serial = 1 )
	{
		byte[][] all = [header, tags, .. packets.Select( x => x.ToArray() )];
		return SoundFiles.Ogg( all, i => i < 2 ? 0 : (i - 1) * 960 - (i == all.Length - 1 ? cut : 0), serial );
	}

	[TestMethod]
	public void KeepsThePacketsOfAFile()
	{
		var packets = Encode( SoundFiles.Tone( 500, Rate, 4800, 2 ), 2, 96 );
		var read = SoundSource.Read( Ogg( Header( 2, 100, -1541 ), packets, cut: 60 ), "opus" );

		Assert.AreEqual( (Rate, 2, packets.Length * 960 - 160), (read.Rate, read.Channels, read.Frames) );
		Assert.AreEqual( read.Frames, read.Original.Frames );
		Assert.AreEqual( (100, -1541), (BitConverter.ToInt32( read.Original.Header ), BitConverter.ToInt32( read.Original.Header, 4 )) );
		Assert.IsTrue( read.Original.Data.Span.SequenceEqual( packets.SelectMany( x => x.ToArray() ).ToArray() ) );
		for ( var i = 0; i <= packets.Length; i++ )
		{
			Assert.AreEqual( (uint)packets.Take( i ).Sum( x => x.Length ), read.Original.SeekTable[i * 2] );
			Assert.AreEqual( (uint)i * 960, read.Original.SeekTable[i * 2 + 1] );
		}

		// 6.02 dB down
		Assert.AreEqual( .25, SoundFiles.Level( read.Decode().AsSpan( 1000 * 2, 3000 * 2 ), 500, Rate, 2 ), .01 );
	}

	[TestMethod]
	public void RefusesFilesItCannotKeep()
	{
		var packets = Encode( SoundFiles.Tone( 500, Rate, 4800 ), 1, 96 );
		var good = Ogg( Header( 1, 312, 0 ), packets );
		SoundFiles.Above( 0, SoundSource.Read( good, "opus" ).Frames );

		byte[][] all =
		[
			[.. good, .. Ogg( Header( 1, 312, 0 ), packets, serial: 2 )],
			Ogg( Header( 6, 312, 0, 1 ), packets ),
			Ogg( Header( 1, 312, 0 )[..12], packets ),
			Ogg( Header( 1, 312, 0 ), [] ),
			Ogg( Header( 1, 312, 0 ), [new byte[] { 3 }] ),
			Ogg( Header( 1, 20000, 0 ), packets ),
			good[..20],
		];
		foreach ( var (i, file) in all.Index() ) Assert.ThrowsException<CompileException>( () => SoundSource.Read( file, "opus" ), $"File {i}" );
	}

	[TestMethod]
	public void DamagedPacketsDoNotBreakTheDecoder()
	{
		var random = new Random( 1 );
		byte[][] packets = [.. Encode( SoundFiles.Noise( 9600 ), 2, 96 ).Select( x => x.ToArray() ), .. speech.Concat( speechAndMore ).Select( Convert.FromBase64String )];
		var decoder = new OpusDecoder( 2 );
		var output = new float[OpusPacket.MostSamples * 2];
		for ( var i = 0; i < 2000; i++ )
		{
			var packet = packets[random.Next( packets.Length )].ToArray();
			for ( var j = random.Next( 5 ); j >= 0; j-- ) packet[random.Next( packet.Length )] = (byte)random.Next( 256 );
			var length = random.Next( 1, packet.Length + 1 );
			if ( decoder.Decode( packet, 0, length, output ) is > 0 and var count ) Assert.IsTrue( output.AsSpan( 0, count * 2 ).IndexOfAnyExceptInRange( -1e6f, 1e6f ) < 0 );
		}
	}
}
