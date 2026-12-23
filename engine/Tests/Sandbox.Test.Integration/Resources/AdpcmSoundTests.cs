using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NativeEngine;
using Sandbox;
using Sandbox.Audio;
using Sandbox.Tasks;

namespace ResourceTests;

[TestClass]
public class AdpcmSoundTests
{
	const int FormatAdpcm = 3;
	const int MaxBlockBytes = 4096;

	static string scratchName;
	static string scratchPath;

	[ClassInitialize]
	public static void CreateScratch( TestContext context )
	{
		scratchName = $"vsnd_adpcm_{Guid.NewGuid():N}";
		scratchPath = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", scratchName );
		Directory.CreateDirectory( scratchPath );
	}

	[ClassCleanup]
	public static void DeleteScratch()
	{
		Directory.Delete( scratchPath, true );
	}

	static int BlockBytes( int channels, int samplesPerBlock ) => (samplesPerBlock - 2) * channels / 2 + 7 * channels;

	static byte[] WaveHeader( int channels, int samplesPerBlock, int coefficients = 7 )
	{
		var header = new MemoryStream();
		using var w = new BinaryWriter( header );
		w.Write( (ushort)2 );
		w.Write( (ushort)channels );
		w.Write( 22050 );
		w.Write( 22050 * channels / 2 );
		w.Write( (ushort)BlockBytes( channels, samplesPerBlock ) );
		w.Write( (ushort)4 );
		w.Write( (ushort)32 );
		w.Write( (ushort)samplesPerBlock );
		w.Write( (ushort)coefficients );
		foreach ( var coefficient in new short[] { 256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232 } ) w.Write( coefficient );
		return header.ToArray();
	}

	internal static byte[] Compile( int channels, byte[] header, int? headerCount = null, byte format = FormatAdpcm, int size = MaxBlockBytes * 4 )
	{
		var stream = new byte[size];
		if ( format == FormatAdpcm && header.Length >= 14 )
		{
			int block = BitConverter.ToUInt16( header, 12 );
			for ( int i = 0; block >= 7 * channels && i + block <= size; i += block )
				for ( int c = 0; c < channels; c++ )
					stream[i + channels + 2 * c] = 16;
		}

		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( (ushort)22050 );
		w.Write( format );
		w.Write( (byte)channels );
		w.Write( -1 );
		w.Write( stream.Length );
		w.Write( 1f );
		w.Write( 0 );
		w.Write( 28 );
		w.Write( headerCount ?? header.Length );
		w.Write( stream.Length );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( header );

		var file = new MemoryStream();
		using var f = new BinaryWriter( file );
		f.Write( 28 + (int)data.Length );
		f.Write( (ushort)12 );
		f.Write( (ushort)5 );
		f.Write( 8 );
		f.Write( 1 );
		f.Write( "DATA"u8 );
		f.Write( 8 );
		f.Write( (int)data.Length );
		f.Write( data.ToArray() );
		f.Write( stream );
		return file.ToArray();
	}

	static SoundFile Load( byte[] file )
	{
		var name = $"{scratchName}/{Guid.NewGuid():N}.vsnd";
		File.WriteAllBytes( Path.Combine( scratchPath, Path.GetFileName( name ) + "_c" ), file );

		return SoundFile.Load( name );
	}

	[TestMethod]
	public void CompiledPcmSharesSamplesAcrossVoices()
	{
		// Reuse the compiled resource layout with a mono PCM8 payload and no ADPCM header.
		var file = Compile( 1, [], format: (byte)SoundFormat.PCM8 );
		file[^(MaxBlockBytes * 4)] = 224;
		var name = $"{scratchName}/{Guid.NewGuid():N}.vsnd";
		File.WriteAllBytes( Path.Combine( scratchPath, Path.GetFileName( name ) + "_c" ), file );

		using var scope = SyncContext.Scope( SyncContext.MainThread );
		var sound = SoundFile.Load( name );
		Assert.IsNotNull( sound );
		var timer = Stopwatch.StartNew();
		var load = sound.LoadAsync();
		Assert.AreSame( load, sound.LoadAsync() );
		while ( !load.IsCompleted )
		{
			Assert.IsTrue( timer.Elapsed.TotalSeconds < 10, "PCM header did not load" );
			g_pResourceSystem.UpdateSimple();
			SyncContext.MainThread.ProcessQueue();
			Thread.Sleep( 1 );
		}
		Assert.IsTrue( load.GetAwaiter().GetResult() );

		var clip = sound.CreateVoice() as PcmClip;
		Assert.IsNotNull( clip );
		Assert.AreEqual( 0x6060, (int)clip.GetSamples( false )[0] );
		using var first = new SoundHandle( sound, null, 0 );
		using var second = new SoundHandle( sound, null, 0 );
		Assert.IsNotNull( first.sampler );
		Assert.IsNotNull( second.sampler );
		first.sampler.SamplePosition = 100;
		Assert.AreEqual( 0, second.sampler.SamplePosition );
		var shared = sound.CreateVoice();
		Assert.AreSame( clip, shared );
	}

	[TestMethod]
	public void DecodesWholeAdpcmBlocksOnce()
	{
		// 500 frames occupy 256 bytes per mono block.
		var file = Compile( 1, WaveHeader( 1, 500 ) );
		BitConverter.GetBytes( (short)1234 ).CopyTo( file, file.Length - MaxBlockBytes * 4 + 5 );
		var sound = Load( file );
		using var scope = SyncContext.Scope( SyncContext.MainThread );
		var samples = sound.GetSamplesAsync();
		var timer = Stopwatch.StartNew();
		while ( !samples.IsCompleted )
		{
			Assert.IsTrue( timer.Elapsed.TotalSeconds < 10 );
			SyncContext.MainThread.ProcessQueue();
			Thread.Sleep( 1 );
		}
		var pcm = samples.GetAwaiter().GetResult();
		Assert.AreEqual( 500 * 64, pcm.Length );
		Assert.AreEqual( (short)1234, pcm[0] );
		Assert.AreSame( sound.CreateVoice(), sound.CreateVoice() );
	}

	static bool DecoderAccepts( SoundFile sound )
	{
		using var scope = SyncContext.Scope( SyncContext.MainThread );
		var task = sound.LoadAsync();
		var timer = Stopwatch.StartNew();
		while ( !task.IsCompleted )
		{
			Assert.IsTrue( timer.Elapsed.TotalSeconds < 10 );
			g_pResourceSystem.UpdateSimple();
			SyncContext.MainThread.ProcessQueue();
			Thread.Sleep( 1 );
		}
		return task.GetAwaiter().GetResult();
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PreloadRequiresCompleteStream( bool truncated )
	{
		var file = Compile( 1, WaveHeader( 1, 500 ) );
		var sound = Load( truncated ? file[..^1] : file );
		Assert.AreEqual( !truncated, DecoderAccepts( sound ) );
		Assert.AreEqual( !truncated, sound.IsValidForPlayback );
		if ( truncated )
		{
			Assert.IsNull( sound.CreateVoice() );
			return;
		}

		using var sampler = new AudioSampler( sound.CreateVoice() );
		Assert.IsTrue( sampler.IsReadyToMix && sampler.ShouldContinueMixing );
	}

	[TestMethod]
	[DataRow( 1, 500 )]
	[DataRow( 1, 8180 )]
	[DataRow( 2, 4084 )]
	public void BlockThatFitsTheDecoderIsAccepted( int channels, int samplesPerBlock )
	{
		Assert.IsTrue( BlockBytes( channels, samplesPerBlock ) <= MaxBlockBytes );
		Assert.IsTrue( DecoderAccepts( Load( Compile( channels, WaveHeader( channels, samplesPerBlock ) ) ) ) );
	}

	[TestMethod]
	[DataRow( 1, 8182 )]
	[DataRow( 1, 65534 )]
	[DataRow( 2, 4085 )]
	public void BlockLargerThanTheDecoderBufferIsRefused( int channels, int samplesPerBlock )
	{
		Assert.IsTrue( BlockBytes( channels, samplesPerBlock ) > MaxBlockBytes );
		Assert.IsFalse( DecoderAccepts( Load( Compile( channels, WaveHeader( channels, samplesPerBlock ) ) ) ) );
	}

	[TestMethod]
	[DataRow( 1, 2, 500, 7 )]
	[DataRow( 2, 1, 500, 7 )]
	[DataRow( 1, 1, 1, 7 )]
	[DataRow( 1, 1, 501, 7 )]
	[DataRow( 1, 1, 500, 0 )]
	[DataRow( 1, 1, 500, 8 )]
	[DataRow( 1, 0, 500, 7 )]
	public void HeaderTheDecoderCannotUseIsRefused( int channels, int headerChannels, int samplesPerBlock, int coefficients )
	{
		Assert.IsFalse( DecoderAccepts( Load( Compile( channels, WaveHeader( headerChannels, samplesPerBlock, coefficients ) ) ) ) );
	}

	[TestMethod]
	public void SoundWithoutAHeaderIsRefused()
	{
		Assert.IsFalse( DecoderAccepts( Load( Compile( 1, [] ) ) ) );
	}

	[TestMethod]
	public void HeaderLargerThanTheDataBlockIsRefused()
	{
		var sound = Load( Compile( 1, WaveHeader( 1, 500 ), headerCount: 1 << 20 ) );
		Assert.IsFalse( DecoderAccepts( sound ) );
	}
}
