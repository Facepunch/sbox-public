using System;

namespace BytePackTests;

[TestClass]
public class ValueAllocationsTest
{
	[TestMethod, TestCategory( Allocations.Category )]
	public void PodValuesSerializeWithoutBoxing()
	{
		var packer = new BytePack();

		// The stream's buffer is pooled, so making one each pass allocates nothing either
		Allocations.AssertSettles( "Serializing vectors and rotations", () =>
		{
			var stream = ByteStream.Create( 64 * 1024 );
			try
			{
				for ( var i = 0; i < 1000; i++ )
				{
					packer.SerializeTo( ref stream, new Vector3( i, 0, 0 ) );
					packer.SerializeTo( ref stream, Rotation.FromYaw( i ) );
				}
			}
			finally
			{
				stream.Dispose();
			}
		} );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void PodValuesDeserializeWithoutBoxing()
	{
		var packer = new BytePack();
		var position = packer.Serialize( new Vector3( 1, 2, 3 ) );
		var rotation = packer.Serialize( Rotation.FromYaw( 45 ) );

		Assert.AreEqual( new Vector3( 1, 2, 3 ), packer.Deserialize<Vector3>( position ) );
		Assert.AreEqual( Rotation.FromYaw( 45 ), packer.Deserialize<Rotation>( rotation ) );

		Allocations.AssertSettles( "Deserializing vectors and rotations", () =>
		{
			for ( var i = 0; i < 1000; i++ )
			{
				packer.Deserialize<Vector3>( position );
				packer.Deserialize<Rotation>( rotation );
			}
		} );
	}

	[TestMethod]
	public void TypedDeserializeFallsBackForOtherTypes()
	{
		var packer = new BytePack();

		Assert.AreEqual( "hello", packer.Deserialize<string>( packer.Serialize( "hello" ) ) );
		Assert.AreEqual( (object)7, packer.Deserialize<object>( packer.Serialize( 7 ) ) );
		Assert.ThrowsException<InvalidCastException>( () => packer.Deserialize<float>( packer.Serialize( 7 ) ) );
	}

	[TestMethod]
	public void PodValuesKeepTheBoxedWireFormat()
	{
		var packer = new BytePack();
		var transform = new Transform( new Vector3( 1, 2, 3 ), Rotation.FromPitch( 30 ), 2 );

		CollectionAssert.AreEqual( packer.Serialize<object>( transform ), packer.Serialize( transform ) );
		CollectionAssert.AreEqual( packer.Serialize<object>( 7 ), packer.Serialize( 7 ) );
		Assert.AreEqual( transform, packer.Deserialize( packer.Serialize( transform ) ) );
	}
}
