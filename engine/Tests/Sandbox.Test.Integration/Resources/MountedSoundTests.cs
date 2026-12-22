using Borealis.Source2.Sounds;
using Sandbox.Mounting;
using Sandbox.Resources;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class MountedSoundTests
{
	[TestMethod]
	public async Task ValveSoundUsesControlBlockAndStreamedSamples()
	{
		var writer = new ResourceWriter { ResourceVersion = 5 };
		writer.SetDataBlock( [] );
		var control = AnimationResourceGuidTests.CompileData( new JsonObject
		{
			["m_vSound"] = new JsonObject
			{
				["m_nFormat"] = "PCM16",
				["m_nChannels"] = 1,
				["m_nRate"] = 44100,
				["m_nLoopStart"] = 1,
				["m_nLoopEnd"] = 3,
				["m_nSampleCount"] = 4,
				["m_flDuration"] = 4f / 44100,
				["m_nStreamingSize"] = 8
			}
		} );
		writer.RegisterAdditionalBlock( BinaryPrimitives.ReadUInt32LittleEndian( "CTRL"u8 ), control );
		writer.SetStreamingData( [1, 0, 2, 0, 3, 0, 4, 0] );
		var bytes = writer.ToArray();
		var resource = SoundResource.Read( bytes );
		Assert.AreEqual( (1, 3), (resource.LoopStart, resource.LoopEnd) );
		Assert.ThrowsException<InvalidDataException>( () => SoundResource.Read( bytes[..^1] ) );

		var compiled = CompiledSound.Read( bytes );
		Assert.ThrowsException<InvalidOperationException>( () => compiled.CreateFromOpusPackets( "pcm.vsnd", [], 0 ) );
		var sound = compiled.Create( $"mount://test/{Guid.NewGuid():N}.vsnd" );
		CollectionAssert.AreEqual( new short[] { 1, 2, 3, 4 }, await sound.GetSamplesAsync() );
	}

	[TestMethod]
	public void OpusUsesSeekOffsetsAndTrimsEncoderDelayAndPadding()
	{
		static SoundFile Load( int skip, bool invalidPacket = false )
		{
			var writer = new ResourceWriter { ResourceVersion = 5 };
			// Two silent 960-frame packets. The header and seek table follow the fixed DATA fields.
			int[] fields = [
				48000 | (4 << 16) | (1 << 24), -1, 1500, BitConverter.SingleToInt32Bits( 1500f / 48000 ),
				0, 28, 8, 6, 24, 6, 0, 0,
				skip, 0,
				0, 0, 3, 960, 6, 1920
			];
			var data = new byte[fields.Length * sizeof( int )];
			for ( int i = 0; i < fields.Length; i++ )
				BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( i * 4 ), fields[i] );

			writer.SetDataBlock( data );
			writer.SetStreamingData( [0xf8, 0xff, 0xfe, 0xf8, 0xff, 0xfe] );
			var bytes = writer.ToArray();
			var resource = CompiledResource.Read( bytes );
			Assert.AreEqual( data.Length, resource.GetBlock( "DATA" ).Length );
			var sound = CompiledSound.Read( bytes );
			Assert.AreEqual( SoundFormat.Opus, sound.Format );
			Assert.ThrowsException<InvalidOperationException>( () => sound.Create( "opus.vsnd" ) );
			Assert.AreEqual( skip, BinaryPrimitives.ReadInt32LittleEndian( sound.WaveHeader ) );
			var secondPacket = checked((int)sound.SeekTable[2]);
			Assert.AreEqual( 3, secondPacket );
			return sound.CreateFromOpusPackets( $"mount://test/{Guid.NewGuid():N}.vsnd",
				[sound.Samples[..secondPacket], invalidPacket ? ReadOnlyMemory<byte>.Empty : sound.Samples[secondPacket..]], skip );
		}

		Assert.AreEqual( 1500, Load( 312 ).native.GetSampleCount() );
		Assert.ThrowsException<ArgumentException>( () => Load( 312, invalidPacket: true ) );
		Assert.ThrowsException<InvalidDataException>( () => Load( 500 ) );
	}
}
