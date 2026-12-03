using Borealis.Source2.Sounds;
using System;
using System.Buffers.Binary;
using System.IO;

namespace BorealisTests;

/// <summary>
/// <see cref="SoundResource"/> on compiled sounds made here: each resource version's layout, the old versions brought up to
/// date as the sound system's load does, and what doesn't fit rejected.
/// </summary>
[TestClass]
public class SoundResourceTests
{
	static readonly int[] DiskSizes = [32, 40, 44, 44, 48, 48];

	/// <summary>
	/// A <c>.vsnd_c</c> of one DATA block: its fields for <paramref name="version"/>, then the wave header and seek table
	/// they point at, then the samples after the resource header.
	/// </summary>
	static byte[] Make( int version, uint info, int loopStart, uint sampleCount, float duration, byte[] waveHeader, uint[] seek, int loopEnd, byte[] samples )
	{
		var fixedSize = DiskSizes[version];
		var blockSize = fixedSize + waveHeader.Length + seek.Length * 4;
		const int blockAt = 28;
		var headerSize = blockAt + blockSize;
		var data = new byte[headerSize + samples.Length];

		BinaryPrimitives.WriteUInt32LittleEndian( data, (uint)headerSize );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 4 ), 12 );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 6 ), (ushort)version );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 8 ), 8 );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 12 ), 1 );
		"DATA"u8.CopyTo( data.AsSpan( 16 ) );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 20 ), blockAt - 20 );
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 24 ), blockSize );

		var block = data.AsSpan( blockAt, blockSize );
		BinaryPrimitives.WriteUInt32LittleEndian( block, info );
		BinaryPrimitives.WriteInt32LittleEndian( block[4..], loopStart );
		BinaryPrimitives.WriteUInt32LittleEndian( block[8..], sampleCount );
		BinaryPrimitives.WriteSingleLittleEndian( block[12..], duration );
		if ( waveHeader.Length > 0 )
		{
			BinaryPrimitives.WriteInt32LittleEndian( block[20..], fixedSize - 20 );
			BinaryPrimitives.WriteInt32LittleEndian( block[24..], waveHeader.Length );
			waveHeader.CopyTo( block[fixedSize..] );
		}

		BinaryPrimitives.WriteInt32LittleEndian( block[28..], samples.Length );
		if ( version >= 1 && seek.Length > 0 )
		{
			var at = fixedSize + waveHeader.Length;
			BinaryPrimitives.WriteInt32LittleEndian( block[32..], at - 32 );
			BinaryPrimitives.WriteInt32LittleEndian( block[36..], seek.Length );
			for ( int i = 0; i < seek.Length; i++ ) BinaryPrimitives.WriteUInt32LittleEndian( block[(at + i * 4)..], seek[i] );
		}

		if ( version >= 4 ) BinaryPrimitives.WriteInt32LittleEndian( block[44..], loopEnd );
		samples.CopyTo( data.AsSpan( headerSize ) );
		return data;
	}

	[TestMethod]
	public void CurrentVersionReadsAsWritten()
	{
		// 48 kHz Opus, stereo
		var info = 48000u | (4u << 16) | (2u << 24);
		var samples = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
		var sound = SoundResource.Read( Make( 5, info, 100, 4800, 0.1f, [9, 8], [0, 0, 7, 4800, 7], 4000, samples ) );

		Assert.AreEqual( 5, sound.Version );
		Assert.AreEqual( 48000, sound.Rate );
		Assert.AreEqual( SoundEncoding.Opus, sound.Format );
		Assert.AreEqual( 2, sound.Channels );
		Assert.AreEqual( 100, sound.LoopStart );
		Assert.AreEqual( 4000, sound.LoopEnd );
		Assert.AreEqual( 4800, sound.SampleCount );
		Assert.AreEqual( 0.1f, sound.Duration );
		CollectionAssert.AreEqual( new byte[] { 9, 8 }, sound.WaveHeader );
		CollectionAssert.AreEqual( new uint[] { 0, 0, 7, 4800, 7 }, sound.SeekTable );
		CollectionAssert.AreEqual( samples, sound.Samples.ToArray() );
		Assert.AreEqual( 4, sound.SampleFrameSize );
	}

	/// <summary>Version 3's bit-packed info: type 2 bits, bits 5, channels 2, sample size 3, format 2, rate 17.</summary>
	static uint V3Info( uint type, uint bits, uint channels, uint format, uint rate ) => type | (bits << 2) | (channels << 7) | (2u << 9) | (format << 12) | (rate << 14);

	[TestMethod]
	public void OldVersionsAreBroughtUpToDate()
	{
		// WAV, 8-bit, mono, PCM
		var pcm8 = SoundResource.Read( Make( 3, V3Info( 1, 8, 1, 1, 22050 ), 5, 10, 1, [], [], 0, new byte[10] ) );
		Assert.AreEqual( (SoundEncoding.Pcm8, 22050, 1, 5, 0), (pcm8.Format, pcm8.Rate, pcm8.Channels, pcm8.LoopStart, pcm8.LoopEnd) );
		Assert.AreEqual( 8, pcm8.BitsPerSample );

		// WAV with ADPCM's format, stereo
		var adpcm = SoundResource.Read( Make( 3, V3Info( 1, 4, 2, 2, 44100 ), -1, 10, 1, [], [], 0, new byte[10] ) );
		Assert.AreEqual( (SoundEncoding.Adpcm, 44100, 2, 1), (adpcm.Format, adpcm.Rate, adpcm.Channels, adpcm.SampleFrameSize) );

		// MP3 looped only from version 3
		var mp3v2 = SoundResource.Read( Make( 2, V3Info( 2, 16, 2, 1, 44100 ), 50, 10, 1, [], [], 0, new byte[4] ) );
		Assert.AreEqual( (SoundEncoding.Mp3, -1), (mp3v2.Format, mp3v2.LoopStart) );
		var mp3v3 = SoundResource.Read( Make( 3, V3Info( 2, 16, 2, 1, 44100 ), 50, 10, 1, [], [], 0, new byte[4] ) );
		Assert.AreEqual( 50, mp3v3.LoopStart );

		// Version 0 has no seek table; a rate past 16 bits wraps into the newer info's ushort, as the load's does
		var v0 = SoundResource.Read( Make( 0, V3Info( 1, 16, 1, 1, 96000 ), -1, 1, 1, [], [], 0, new byte[2] ) );
		Assert.AreEqual( (SoundEncoding.Pcm16, 96000 & 0xFFFF, 0), (v0.Format, v0.Rate, v0.SeekTable.Length) );
	}

	[TestMethod]
	public void WhatDoesntFitIsRejected()
	{
		var good = Make( 5, 44100u | (2u << 24), -1, 2, 1, [1, 2, 3], [5], 0, new byte[8] );
		_ = SoundResource.Read( good );

		void Rejected( string what, Action<byte[]> change )
		{
			var bad = (byte[])good.Clone();
			change( bad );
			Assert.ThrowsException<InvalidDataException>( () => SoundResource.Read( bad ), what );
		}

		Rejected( "a version past 5", x => BinaryPrimitives.WriteUInt16LittleEndian( x.AsSpan( 6 ), 6 ) );
		Rejected( "a DATA block smaller than its version's fields", x => BinaryPrimitives.WriteInt32LittleEndian( x.AsSpan( 24 ), 40 ) );
		Rejected( "samples past the end", x => BinaryPrimitives.WriteInt32LittleEndian( x.AsSpan( 28 + 28 ), 9 ) );
		Rejected( "a wave header past the block", x => BinaryPrimitives.WriteInt32LittleEndian( x.AsSpan( 28 + 24 ), 100 ) );
		Rejected( "a seek table before the block", x => BinaryPrimitives.WriteInt32LittleEndian( x.AsSpan( 28 + 32 ), -100 ) );
		Rejected( "an unknown format", x => x[28 + 2] = 6 );
		Assert.ThrowsException<InvalidDataException>( () => SoundResource.Read( good.AsSpan( 0, good.Length - 1 ).ToArray() ) );
	}
}
