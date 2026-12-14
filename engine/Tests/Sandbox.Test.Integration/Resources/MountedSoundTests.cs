using Borealis.Source2.Sounds;
using Sandbox.Mounting.Source2;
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

		var sound = SoundLoader.ReadSound( $"mount://test/{Guid.NewGuid():N}.vsnd", bytes );
		CollectionAssert.AreEqual( new short[] { 1, 2, 3, 4 }, await sound.GetSamplesAsync() );
	}

	[TestMethod]
	public void OpusUsesSeekOffsetsAndTrimsEncoderDelayAndPadding()
	{
		static SoundFile Load( int skip, int secondPacket )
		{
			var writer = new ResourceWriter { ResourceVersion = 5 };
			// Two silent 960-frame packets. The header and seek table follow the fixed DATA fields.
			int[] fields = [
				48000 | (4 << 16) | (1 << 24), -1, 1500, BitConverter.SingleToInt32Bits( 1500f / 48000 ),
				0, 28, 8, 6, 24, 6, 0, 0,
				skip, 0,
				0, 0, secondPacket, 960, 6, 1920
			];
			var data = new byte[fields.Length * sizeof( int )];
			for ( int i = 0; i < fields.Length; i++ )
				BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( i * 4 ), fields[i] );

			writer.SetDataBlock( data );
			writer.SetStreamingData( [0xf8, 0xff, 0xfe, 0xf8, 0xff, 0xfe] );
			return SoundLoader.ReadSound( $"mount://test/{Guid.NewGuid():N}.vsnd", writer.ToArray() );
		}

		Assert.AreEqual( 1500, Load( 312, 3 ).native.GetSampleCount() );
		Assert.ThrowsException<InvalidDataException>( () => Load( 312, 7 ) );
		Assert.ThrowsException<InvalidDataException>( () => Load( 500, 3 ) );
	}
}
