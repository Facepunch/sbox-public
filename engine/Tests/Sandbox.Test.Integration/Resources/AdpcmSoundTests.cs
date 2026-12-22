using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NativeEngine;
using Sandbox.Audio;

namespace ResourceTests;

[TestClass]
public class AdpcmSoundTests
{
	const int FormatAdpcm = 3;
	const int MaxBlockBytes = 4096;

	static string scratchName;
	static string scratchPath;
	static readonly List<HResourceManifest> manifests = new();

	[ClassInitialize]
	public static void CreateScratch( TestContext context )
	{
		scratchName = $"vsnd_adpcm_{Guid.NewGuid():N}";
		scratchPath = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", scratchName );
		Directory.CreateDirectory( scratchPath );
	}

	// Release manifests in the engine run that created them. Class cleanup runs at the end of the assembly,
	// after a test may have restarted the engine and freed them.
	[TestCleanup]
	public void DestroyManifests()
	{
		foreach ( var manifest in manifests ) g_pResourceSystem.DestroyResourceManifest( manifest );
		manifests.Clear();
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

	static byte[] Compile( int channels, byte[] header, int? headerCount = null )
	{
		var stream = new byte[MaxBlockBytes * 4];

		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( (ushort)22050 );
		w.Write( (byte)FormatAdpcm );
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

	static CSfxTable Load( byte[] file )
	{
		var name = $"{scratchName}/{Guid.NewGuid():N}.vsnd";
		File.WriteAllBytes( Path.Combine( scratchPath, Path.GetFileName( name ) + "_c" ), file );

		var manifest = g_pResourceSystem.LoadResourceInManifest( name );
		manifests.Add( manifest );

		var timer = Stopwatch.StartNew();
		while ( !g_pResourceSystem.IsManifestLoaded( manifest ) )
		{
			Assert.IsTrue( timer.Elapsed < TimeSpan.FromSeconds( 10 ), "Sound resource did not load" );
			g_pResourceSystem.UpdateSimple();
			Thread.Sleep( 1 );
		}

		var sound = g_pSoundSystem.PrecacheSound( name );
		if ( sound.IsNull ) Assert.Inconclusive( "Native sound system can't load compiled sounds on this machine (no audio device?)" );

		if ( sound.IsValidForPlayback() ) g_pSoundSystem.PreloadSound( sound );
		return sound;
	}

	// Header validation runs before the first sound system update.
	static bool MixerAccepts( CSfxTable sound )
	{
		Assert.IsTrue( sound.IsValidForPlayback() );
		using var sampler = new AudioSampler( sound.CreateMixer() );
		return sampler.ShouldContinueMixing;
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PreloadRequiresCompleteStream( bool truncated )
	{
		var file = Compile( 1, WaveHeader( 1, 500 ) );
		var sound = Load( truncated ? file[..^1] : file );
		Assert.IsTrue( sound.IsValidForPlayback() );
		using var sampler = new AudioSampler( sound.CreateMixer() );
		var timer = Stopwatch.StartNew();
		while ( !sampler.IsReadyToMix && sampler.ShouldContinueMixing )
		{
			Assert.IsTrue( timer.Elapsed < TimeSpan.FromSeconds( 5 ), "Sound preload did not finish" );
			g_pSoundSystem.Update( false );
			Thread.Sleep( 1 );
		}

		Assert.AreEqual( !truncated, sampler.IsReadyToMix );
		Assert.AreEqual( !truncated, sampler.ShouldContinueMixing );
	}

	[TestMethod]
	[DataRow( 1, 500 )]
	[DataRow( 1, 8180 )]
	[DataRow( 2, 4084 )]
	public void BlockThatFitsTheDecoderIsAccepted( int channels, int samplesPerBlock )
	{
		Assert.IsTrue( BlockBytes( channels, samplesPerBlock ) <= MaxBlockBytes );
		Assert.IsTrue( MixerAccepts( Load( Compile( channels, WaveHeader( channels, samplesPerBlock ) ) ) ) );
	}

	[TestMethod]
	[DataRow( 1, 8182 )]
	[DataRow( 1, 65534 )]
	[DataRow( 2, 4085 )]
	public void BlockLargerThanTheDecoderBufferIsRefused( int channels, int samplesPerBlock )
	{
		Assert.IsTrue( BlockBytes( channels, samplesPerBlock ) > MaxBlockBytes );
		Assert.IsFalse( MixerAccepts( Load( Compile( channels, WaveHeader( channels, samplesPerBlock ) ) ) ) );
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
		Assert.IsFalse( MixerAccepts( Load( Compile( channels, WaveHeader( headerChannels, samplesPerBlock, coefficients ) ) ) ) );
	}

	[TestMethod]
	public unsafe void SoundWithoutAHeaderIsRefused()
	{
		// What SoundFile.FromPcm creates for 32 bit samples
		var samples = new byte[1024];
		fixed ( byte* data = samples )
		{
			var sound = g_pSoundSystem.CreateSound( $"adpcm_test_{Guid.NewGuid():N}.vsnd", 1, 22050, FormatAdpcm, samples.Length, 1f, -1, 0, (IntPtr)data, samples.Length );
			Assert.IsFalse( sound.IsNull );
			Assert.IsFalse( MixerAccepts( sound ) );
		}
	}

	[TestMethod]
	public void HeaderLargerThanTheDataBlockIsRefused()
	{
		var sound = Load( Compile( 1, WaveHeader( 1, 500 ), headerCount: 1 << 20 ) );
		Assert.IsFalse( sound.IsValidForPlayback() );
	}
}
