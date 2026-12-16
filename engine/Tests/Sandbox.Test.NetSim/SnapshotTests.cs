using Sandbox.Network;
using System.Text.Json;

namespace NetSim;

// Mount a compiled scene just for this simulation. Both peers read it through the real join path.
internal sealed class SnapshotSceneMount : IDisposable
{
	readonly BaseFileSystem previous = Sandbox.Engine.GlobalContext.Current.FileMount;
	readonly BaseFileSystem files = FileSystem.CreateMemoryFileSystem();

	public SnapshotSceneMount()
	{
		Sandbox.Engine.GlobalContext.Current.FileMount = files;
	}

	public void Save( string path, bool mounted = true )
	{
		var json = JsonSerializer.Serialize( new { GameObjects = Game.ActiveScene.CreateSceneFile().GameObjects } );
		var file = Game.ActiveScene.Source as SceneFile ?? new SceneFile();
		file.LoadFromJson( json );
		if ( Game.ActiveScene.Source != file )
		{
			file.RegisterWeakResourceId( path );
			file.Register( path );
			Game.ActiveScene.Source = file;
		}

		if ( !mounted ) return;
		var writer = new Sandbox.Resources.ResourceWriter();
		writer.SetDataBlock( System.Text.Encoding.UTF8.GetBytes( json ) );
		files.WriteAllBytes( file.ResourcePath + "_c", writer.ToArray() );
	}

	public void Dispose() => Sandbox.Engine.GlobalContext.Current.FileMount = previous;
}

[TestClass]
public class SnapshotTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	[TestMethod]
	public void WorkerKeepsLargeStringsAndIdsAsCaptured()
	{
		using var sim = new NetSimulation();
		sim.As( sim.Host, () =>
		{
			var player = SerializationScene.SpawnPlayer( new Vector3( 0.00001f, 0, 0 ) );
			var stats = player.Components.Get<SimStats>();
			var prop = new GameObject( true, "scene prop" ).Components.Create<SimStats>();
			stats.Bio = prop.Bio = string.Concat( Enumerable.Repeat( "quotes \" + & <雪>\n", 1024 ) );
			stats.DisplayName = new string( 'x', 5000 );
			stats.Target = player.Children[0];
			var expected = SnapshotMsg.Create();
			sim.Host.SceneSystem.GetSnapshot( null, ref expected );
			var captured = sim.Host.SceneSystem.CaptureForDump();
			stats.Bio = prop.Bio = "after capture";
			player.DestroyImmediate();

			var actual = Task.Run( captured.Materialize ).GetAwaiter().GetResult();
			Assert.AreEqual( expected.SceneData, actual.SceneData );
			var before = (ObjectCreateMsg)expected.NetworkObjects.Single();
			var after = (ObjectCreateMsg)actual.NetworkObjects.Single();
			CollectionAssert.AreEqual( before.JsonData, after.JsonData );
		} );
	}

	[TestMethod]
	[DataRow( "matching" )]
	[DataRow( "changed" )]
	[DataRow( "missing" )]
	public void JoinWithAuthoredSceneAndRuntimeOverrides( string source )
	{
		using var sim = new NetSimulation();
		using var mount = new SnapshotSceneMount();
		var path = $"netsim/snapshot-{source}.scene";
		var ids = sim.As( sim.Host, () =>
		{
			var props = Enumerable.Range( 0, 500 ).Select( i =>
			{
				var go = new GameObject( true, $"Prop {i}" ) { LocalPosition = new Vector3( i, i * 2, i * 3 ) };
				go.Components.Create<SimProp>();
				return go;
			} ).ToArray();

			mount.Save( path, mounted: source != "missing" );
			props[0].Name = "changed";
			props[1].DestroyImmediate();
			var added = new GameObject( true, "added" );
			return (changed: props[0].Id, removed: props[1].Id, added: added.Id, kept: props[499].Id);
		} );

		var client = sim.AddClient();
		if ( source == "changed" )
		{
			// Hotload after the client advertised the file. The host can only send a full snapshot.
			for ( int i = 0; i < 300 && client.ToHost.JoinBaseline is null; i++ ) sim.Step();
			Assert.IsNotNull( client.ToHost.JoinBaseline );
			sim.As( sim.Host, () => mount.Save( path ) );
		}
		for ( int i = 0; i < 300 && !client.IsConnected; i++ ) sim.Step();
		Assert.IsTrue( client.IsConnected );
		Assert.IsNull( client.ToHost.JoinBaseline );
		Assert.IsTrue( client.ToHost.Remote.SnapshotDecodedBytes > client.ToHost.Remote.SnapshotBytes );
		Assert.AreEqual( source == "matching" ? 1 : 0, sim.Host.Sent.SceneDeltas );
		sim.As( client, () =>
		{
			var directory = client.Scene.Directory;
			Assert.AreEqual( "changed", directory.FindByGuid( ids.changed ).Name );
			Assert.IsNull( directory.FindByGuid( ids.removed ) );
			Assert.AreEqual( "added", directory.FindByGuid( ids.added ).Name );
			Assert.AreEqual( new Vector3( 499, 998, 1497 ), directory.FindByGuid( ids.kept ).LocalPosition );
		} );
	}
}
