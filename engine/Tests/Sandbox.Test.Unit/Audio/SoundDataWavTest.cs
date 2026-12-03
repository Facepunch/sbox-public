using System;
using System.Collections.Generic;
using System.Text;

namespace AudioTests;

/// <summary>
/// Pins the WAV loop parse. Sound editors mark a loop with a "cue " chunk rather than any
/// per-sound flag, so SoundData has to read it or those sounds never loop.
/// </summary>
[TestClass]
public class SoundDataWavTest
{
	/// <summary>
	/// A minimal 8-bit mono WAV, optionally carrying the cue (and cue + mark) chunks that declare
	/// a loop. Laid out the way real WAVs are: fmt, data, LIST, cue, LIST.
	/// </summary>
	private static byte[] Wav( int sampleCount, int? cuePoint = null, int? markLength = null )
	{
		var body = new List<byte>();

		void Chunk( string id, Action<List<byte>> write )
		{
			var payload = new List<byte>();
			write( payload );

			body.AddRange( Encoding.ASCII.GetBytes( id ) );
			body.AddRange( BitConverter.GetBytes( payload.Count ) );
			body.AddRange( payload );

			if ( payload.Count % 2 != 0 )
				body.Add( 0 );
		}

		Chunk( "fmt ", p =>
		{
			p.AddRange( BitConverter.GetBytes( (ushort)1 ) );    // PCM
			p.AddRange( BitConverter.GetBytes( (ushort)1 ) );    // mono
			p.AddRange( BitConverter.GetBytes( 22050 ) );        // rate
			p.AddRange( BitConverter.GetBytes( 22050 ) );        // bytes/sec
			p.AddRange( BitConverter.GetBytes( (ushort)1 ) );    // block align
			p.AddRange( BitConverter.GetBytes( (ushort)8 ) );    // bits
		} );

		Chunk( "data", p => p.AddRange( new byte[sampleCount] ) );

		// An INFO list often precedes the cue; the parse has to skip it and only
		// treat a LIST *after* the cue as the loop marker.
		Chunk( "LIST", p =>
		{
			p.AddRange( Encoding.ASCII.GetBytes( "INFO" ) );
			p.AddRange( new byte[24] );
		} );

		if ( cuePoint is null )
			return Riff( body );

		Chunk( "cue ", p =>
		{
			p.AddRange( BitConverter.GetBytes( 1 ) );            // one cue point
			p.AddRange( new byte[20] );                          // id, position, chunk id/start
			p.AddRange( BitConverter.GetBytes( cuePoint.Value ) );
		} );

		if ( markLength is not null )
		{
			Chunk( "LIST", p =>
			{
				p.AddRange( Encoding.ASCII.GetBytes( "adtl" ) );
				p.AddRange( new byte[12] );
				p.AddRange( BitConverter.GetBytes( markLength.Value ) );  // +24
				p.AddRange( Encoding.ASCII.GetBytes( "mark" ) );          // +28
			} );
		}

		return Riff( body );
	}

	private static byte[] Riff( List<byte> body )
	{
		var wav = new List<byte>();
		wav.AddRange( Encoding.ASCII.GetBytes( "RIFF" ) );
		wav.AddRange( BitConverter.GetBytes( body.Count + 4 ) );
		wav.AddRange( Encoding.ASCII.GetBytes( "WAVE" ) );
		wav.AddRange( body );
		return wav.ToArray();
	}

	[TestMethod]
	[DataRow( 5, 4 )]
	[DataRow( 3, 3 )]
	public void AdpcmReadsOnlyFramesPresentInTheData( int fact, int frames )
	{
		byte[] format = [
			2, 0, 1, 0, 0x11, 0x2b, 0, 0, 0x22, 0x56, 0, 0, 8, 0, 4, 0,
			8, 0, 4, 0, 1, 0, 0, 1, 0, 0
		];
		// Predictor zero, delta 16, samples 200 and 100, two zero nibbles.
		byte[] block = [0, 16, 0, 200, 0, 100, 0, 0];
		var body = new List<byte>();
		foreach ( var (name, payload) in new[] { ("fmt ", format), ("fact", BitConverter.GetBytes( fact )), ("data", block) } )
		{
			body.AddRange( Encoding.ASCII.GetBytes( name ) );
			body.AddRange( BitConverter.GetBytes( payload.Length ) );
			body.AddRange( payload );
		}

		var decoded = SoundData.FromWav( Riff( body ) );
		short[] expected = [100, 200, 200, 200];
		var actual = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>( decoded.PCMData.AsSpan() );
		Assert.AreEqual( (uint)frames, decoded.SampleCount );
		CollectionAssert.AreEqual( expected.AsSpan( 0, frames ).ToArray(), actual.ToArray() );
	}

	[TestMethod]
	public void ChannelExtractionPreservesFramesRateAndLoop()
	{
		var wav = Wav( 16, cuePoint: 1, markLength: 2 );
		BitConverter.GetBytes( (ushort)2 ).CopyTo( wav, 22 ); // stereo
		BitConverter.GetBytes( 22050 * 4 ).CopyTo( wav, 28 );
		BitConverter.GetBytes( (ushort)4 ).CopyTo( wav, 32 );
		BitConverter.GetBytes( (ushort)16 ).CopyTo( wav, 34 );
		var samples = new short[] { -1, 100, 2, 200, 3, 300, 4, 400 };
		Buffer.BlockCopy( samples, 0, wav, 44, 16 );
		var data = SoundData.FromWav( wav );
		data.SelectChannel( 0 );
		var actual = new short[4]; Buffer.BlockCopy( data.PCMData, 0, actual, 0, 8 );
		CollectionAssert.AreEqual( new short[] { -1, 2, 3, 4 }, actual );
		Assert.AreEqual( (ushort)1, data.Channels );
		Assert.AreEqual( 4u, data.SampleCount );
		Assert.AreEqual( 22050u, data.SampleRate );
		Assert.AreEqual( 1, data.LoopStart );
		Assert.AreEqual( 3, data.LoopEnd );
	}

	[TestMethod]
	public void NoCueChunkMeansNoLoop()
	{
		var data = SoundData.FromWav( Wav( 1000 ) );

		Assert.AreEqual( 1000u, data.SampleCount );
		Assert.AreEqual( -1, data.LoopStart );
		Assert.AreEqual( 0, data.LoopEnd );
	}

	[TestMethod]
	public void CueChunkStartsALoop()
	{
		var data = SoundData.FromWav( Wav( 1000, cuePoint: 128 ) );

		Assert.AreEqual( 128, data.LoopStart );

		// No mark, so the loop runs to the end of the sound.
		Assert.AreEqual( 0, data.LoopEnd );
	}

	[TestMethod]
	public void MarkerEndsTheLoopEarly()
	{
		var data = SoundData.FromWav( Wav( 1000, cuePoint: 100, markLength: 400 ) );

		Assert.AreEqual( 100, data.LoopStart );
		Assert.AreEqual( 500, data.LoopEnd );
	}
}
