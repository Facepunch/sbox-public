using Sandbox.Clutter;

namespace SceneTests;

[TestClass]
[DoNotParallelize]
public class ClutterStorageTests
{
	const string ModelPath = "models/clutter/grassy_patch.vmdl";

	[TestMethod]
	public void VersionOneDefaultsToEnabledShadowsAndPhysics()
	{
		var position = new Vector3( 10, 20, 30 );
		var rotation = Rotation.FromYaw( 45 );
		const float scale = 1.5f;

		using var stream = ByteStream.Create( 256 );
		stream.Write( 1 ); // Blob version
		stream.Write( 1 ); // Model count
		stream.Write( ModelPath );
		stream.Write( 1 ); // Instance count
		stream.Write( position );
		stream.Write( rotation );
		stream.Write( scale );

		var restored = new ClutterGridSystem.ClutterStorage();
		BlobDataSerializer.LoadInto( restored, stream.ToArray() );

		Assert.AreEqual( 1, restored.TotalCount );
		var instance = restored.GetInstances( ModelPath )[0];
		Assert.AreEqual( position, instance.Position );
		Assert.AreEqual( rotation, instance.Rotation );
		Assert.AreEqual( scale, instance.Scale );
		Assert.IsFalse( instance.ShadowsDisabled );
		Assert.IsFalse( instance.PhysicsDisabled );
		CollectionAssert.AreEqual( new[] { ModelPath }, restored.GetReferencedResources().ToArray() );
	}

	[TestMethod]
	public void RoundTripPreservesIndependentSettingsForTheSameModel()
	{
		var storage = new ClutterGridSystem.ClutterStorage();
		var firstPosition = new Vector3( 1, 2, 3 );
		var secondPosition = new Vector3( 4, 5, 6 );
		var thirdPosition = new Vector3( 7, 8, 9 );
		var secondRotation = Rotation.FromYaw( 90 );
		storage.AddInstance( ModelPath, firstPosition, Rotation.Identity );
		storage.AddInstance( ModelPath, secondPosition, secondRotation, 0.75f, castShadows: false, enablePhysics: true );
		storage.AddInstance( ModelPath, thirdPosition, Rotation.Identity, 1.5f, castShadows: true, enablePhysics: false );

		BlobDataSerializer.CapturedBlob blob;
		using ( var context = BlobDataSerializer.Capture() )
		{
			BlobDataSerializer.RegisterBlob( storage );
			blob = context.Detach().Single();
		}

		var restored = new ClutterGridSystem.ClutterStorage();
		BlobDataSerializer.LoadInto( restored, blob.Data );

		Assert.AreEqual( 2, blob.Version );
		Assert.AreEqual( 3, restored.TotalCount );
		var expected = new[]
		{
			new ClutterGridSystem.ClutterStorage.Instance( firstPosition, Rotation.Identity ),
			new ClutterGridSystem.ClutterStorage.Instance( secondPosition, secondRotation, 0.75f ) { ShadowsDisabled = true },
			new ClutterGridSystem.ClutterStorage.Instance( thirdPosition, Rotation.Identity, 1.5f ) { PhysicsDisabled = true }
		};
		CollectionAssert.AreEqual( expected, restored.GetInstances( ModelPath ).ToArray() );
		CollectionAssert.AreEqual( new[] { ModelPath }, restored.GetReferencedResources().ToArray() );
	}
}
