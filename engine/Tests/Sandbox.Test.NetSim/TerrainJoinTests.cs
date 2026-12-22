using System.Text.Json.Nodes;

namespace NetSim;

/// <summary>
/// Holds a terrain's storage like a Terrain does, without its collider: NetSim runs without native physics in CI.
/// </summary>
public sealed class SimTerrainHolder : Component
{
	[Property] public TerrainStorage Storage { get; set; }
}

[TestClass]
public class TerrainJoinTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	const int Resolution = 64;

	static ushort Height( int x, int y, int seed ) => (ushort)((x * 131 + y * 71 + seed * 977) % 65535);

	/// <summary>
	/// A scene map's terrain, embedded and loaded from the scene's blobs like a map's.
	/// </summary>
	static Guid LoadTerrain( NetSimulation sim ) => sim.As( sim.Host, () =>
	{
		var storage = new TerrainStorage { EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" } };
		storage.SetResolution( Resolution );
		for ( var y = 0; y < Resolution; y++ )
			for ( var x = 0; x < Resolution; x++ )
				storage.HeightMap[x + y * Resolution] = Height( x, y, 1 );
		storage.MapsChanged();

		var made = new GameObject( true, "terrain" );
		made.Components.Create<SimTerrainHolder>().Storage = storage;

		JsonObject json;
		using ( var blobs = BlobDataSerializer.Capture() )
		{
			json = made.Serialize();
			blobs.SaveTo( json );
		}

		made.DestroyImmediate();

		var loaded = new GameObject( false );
		using ( BlobDataSerializer.LoadFrom( json ) )
			loaded.Deserialize( json );
		loaded.Enabled = true;

		return loaded.Id;
	} );

	static ushort[] Heights( SimPeer peer, Guid id ) => peer.Scene.Directory.FindByGuid( id )?.Components.Get<SimTerrainHolder>()?.Storage?.HeightMap;

	[TestMethod]
	public void SnapshotStoresRepeatedTerrainOnceAcrossSceneAndObjects()
	{
		using var sim = new NetSimulation();
		var sceneId = LoadTerrain( sim );
		var a = LoadTerrain( sim );
		var b = LoadTerrain( sim );
		sim.As( sim.Host, () =>
		{
			var before = sim.Host.SceneSystem.CaptureForDump().Materialize();
			Assert.IsTrue( before.BlobData?.Length > 0 );
			sim.Host.Scene.Directory.FindByGuid( a ).NetworkSpawn();
			sim.Host.Scene.Directory.FindByGuid( b ).NetworkSpawn();
			var after = sim.Host.SceneSystem.CaptureForDump().Materialize();
			Assert.AreEqual( 2, after.NetworkObjects.Count );
			CollectionAssert.AreEqual( before.BlobData, after.BlobData );
			Assert.IsTrue( after.NetworkObjects.Cast<ObjectCreateMsg>().All( obj => obj.BlobData is null ) );
		} );
		var client = sim.Join();
		var expected = sim.As( sim.Host, () => Heights( sim.Host, sceneId ).ToArray() );
		foreach ( var id in new[] { sceneId, a, b } )
			CollectionAssert.AreEqual( expected, sim.As( client, () => Heights( client, id ) ) );
	}

	/// <summary>
	/// Joiners get the terrain the host has: as loaded while it's unchanged, and as edited once it changes in place.
	/// </summary>
	[TestMethod]
	public void JoinersGetTheHostsTerrain()
	{
		using var sim = new NetSimulation();
		var id = LoadTerrain( sim );

		var first = sim.Join();
		sim.RunSeconds( 0.5f );

		var expected = sim.As( sim.Host, () => Heights( sim.Host, id ).ToArray() );
		CollectionAssert.AreEqual( expected, sim.As( first, () => Heights( first, id ) ), "The first joiner's terrain differs" );

		// Edited in place, and nothing told, like the editor's splat import
		sim.As( sim.Host, () =>
		{
			var storage = sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimTerrainHolder>().Storage;
			for ( var i = 0; i < storage.HeightMap.Length; i++ ) storage.HeightMap[i] = Height( i % Resolution, i / Resolution, 2 );
		} );

		var second = sim.Join();
		sim.RunSeconds( 0.5f );

		expected = sim.As( sim.Host, () => Heights( sim.Host, id ).ToArray() );
		Assert.AreEqual( Height( 3, 5, 2 ), expected[3 + 5 * Resolution] );
		CollectionAssert.AreEqual( expected, sim.As( second, () => Heights( second, id ) ), "The second joiner didn't get the edit" );
	}
}
