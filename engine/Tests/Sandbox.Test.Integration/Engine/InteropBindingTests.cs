using NativeEngine;

namespace Sandbox.Test.Integration;

/// <summary>
/// Exercises generator changes through the paired managed and native bindings.
/// </summary>
[TestClass]
public class InteropBindingTests
{
	/// <summary>
	/// Triangulating a known mesh preserves vertex values, triangle winding and element order.
	/// </summary>
	[TestMethod]
	public void TriangulationPreservesMeshGeometry()
	{
		var world = new PhysicsWorld();
		try
		{
			Vector3[] vertices = [new( 0, 0, 0 ), new( 3, 0, 0 ), new( 0, 4, 0 )];
			var body = new PhysicsBody( world );
			var shape = body.AddMeshShape( vertices, [0, 1, 2] );
			shape.Triangulate( out var positions, out var indices );

			CollectionAssert.AreEqual( vertices, positions );
			CollectionAssert.AreEqual( new uint[] { 0, 1, 2 }, indices );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A heightfield containing only holes still returns a non-null, empty index array.
	/// </summary>
	[TestMethod]
	public void EmptyTriangulationIndices()
	{
		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			byte[] holes = [255, 255, 255, 255];
			var terrain = body.AddHeightFieldShape( new ushort[4], holes, 2, 2, 1, 1 );
			terrain.Triangulate( out var positions, out var indices );
			Assert.AreEqual( 4, positions.Length );
			Assert.AreEqual( 0, indices.Length );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A derived cubemap wrapper can call a method declared on its grandparent.
	/// </summary>
	[TestMethod]
	public void CubemapInheritsSceneObjectFlags()
	{
		var world = new SceneWorld();
		try
		{
			var cube = new SceneCubemap( world );
			var root = ((SceneObject)cube).native;
			Assert.AreEqual( root.GetFlags(), ((CEnvMapSceneObject)root).GetFlags() );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// Copy string-builder and buffer results before their inline bodies destroy local storage.
	/// </summary>
	[TestMethod]
	public void InlineResultsOutliveNativeLocals()
	{
		Assert.IsNotNull( g_pRenderDevice.GetGpuStatsSummary() );
		var value = KeyValues3.Create();
		try
		{
			value.SetValueString( "snapshot" );
			var bytes = value.Save();
			Assert.IsTrue( bytes.Length > 0 );
			CollectionAssert.AreEqual( bytes, value.Save() );
		}
		finally
		{
			value.DeleteThis();
		}
	}

	/// <summary>
	/// The Steam wrappers decode status details even on a headless engine without a session.
	/// </summary>
	[TestMethod]
	public void SteamStatusOutputs()
	{
		SteamNative.NetworkingUtils.GetRelayNetworkStatus( out var relay );
		SteamNative.NetworkingMessages.GetSessionStatus( 0, out _, out var session );
		Assert.IsNotNull( relay );
		Assert.IsNotNull( session );
		if ( !SteamNative.NetworkingMessages.IsAvailable() )
			Assert.AreEqual( "Steam networking is unavailable.", session );
	}
}
