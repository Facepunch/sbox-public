using System;
using System.Runtime.InteropServices;

namespace ResourceTests;

[TestClass]
public class SoundNameAliasTests
{
	static SoundFile Tone( string name, int samples )
	{
		var data = new short[samples];
		return SoundFile.FromPcm( name, MemoryMarshal.AsBytes( data.AsSpan() ), new SoundFile.PcmOptions { Channels = 1, Rate = 44100, Bits = 16 } );
	}

	// The resource system normalises the name, so an alias finds the first sound, whose header doesn't describe the new data
	[TestMethod]
	[DataRow( "sounds\\{0}.vsnd" )]
	[DataRow( "sounds//{0}.vsnd" )]
	[DataRow( "sounds/./{0}.vsnd" )]
	[DataRow( "other/../sounds/{0}.vsnd" )]
	[DataRow( "SOUNDS/{0}.vsnd" )]
	public void AliasedNameNeverPairsDataWithAnotherHeader( string alias )
	{
		var id = $"alias_{Guid.NewGuid():N}";
		var first = Tone( $"sounds/{id}.vsnd", 4096 );
		Assert.IsNotNull( first );
		Assert.AreEqual( 4096, first.SampleCount );

		var second = Tone( string.Format( alias, id ), 1 );

		Assert.IsTrue( second is null || ReferenceEquals( second, first ) || second.SampleCount == 1,
			$"A 1 sample sound reports {second?.SampleCount} samples" );
	}

	[TestMethod]
	public void GeneratedSoundUsesTheSamePathAsLoad()
	{
		var name = $"sounds/{Guid.NewGuid():N}.vsnd";
		var sound = Tone( "/" + name, 64 );
		Assert.IsNotNull( sound );
		Assert.AreSame( sound, SoundFile.Load( name ) );
		Assert.AreSame( sound, SoundFile.Load( "/" + name ) );
		Assert.AreSame( sound, Tone( name, 32 ) );
	}

	[TestMethod]
	public void DistinctNamesStillCreateSounds()
	{
		var id = Guid.NewGuid().ToString( "N" );
		var a = Tone( $"sounds/{id}_a.vsnd", 64 );
		var b = Tone( $"sounds/{id}_b.vsnd", 32 );

		Assert.AreEqual( 64, a.SampleCount );
		Assert.AreEqual( 32, b.SampleCount );
	}
}
