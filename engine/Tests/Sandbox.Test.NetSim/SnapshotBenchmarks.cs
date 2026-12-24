using Sandbox.Network;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace NetSim;

/// <summary>
/// Measure capture separately from total host traffic during a real join. Run with
/// SBOX_NETSIM_BENCH=1, or SBOX_NETSIM_LARGE=1 for the memory-intensive cases.
/// </summary>
[TestClass]
public class SnapshotBenchmarks
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	internal static void MeasureCapture( NetSimulation sim, int samples )
	{
		var times = new double[samples];
		var allocated = new long[samples];
		sim.Host.SceneSystem.CaptureSnapshot( null );
		for ( int i = 0; i < samples; i++ )
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			var start = Stopwatch.GetTimestamp();
			var capture = sim.Host.SceneSystem.CaptureSnapshot( null );
			times[i] = Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
			allocated[i] = GC.GetAllocatedBytesForCurrentThread() - before;
			GC.KeepAlive( capture );
		}
		Console.WriteLine( $"Capture median {times.Order().ElementAt( samples / 2 ):F3} ms, {allocated.Order().ElementAt( samples / 2 )} B" );
	}

	[TestMethod]
	public void DumpReplay()
	{
		var folder = Environment.GetEnvironmentVariable( "SBOX_NETSIM_DUMP" );
		if ( string.IsNullOrEmpty( folder ) )
			Assert.Inconclusive( "set SBOX_NETSIM_DUMP to a directory containing scene.json and objects.zip" );

		using var sim = new NetSimulation();
		var roots = new List<Guid>();
		using var archive = ZipFile.OpenRead( Path.Combine( folder, "objects.zip" ) );
		sim.As( sim.Host, () =>
		{
			var snapshot = sim.Host.SceneSystem.CaptureForDump().Materialize();
			using var scene = JsonDocument.Parse( File.ReadAllBytes( Path.Combine( folder, "scene.json" ) ) );
			snapshot.SceneData = JsonSerializer.Serialize( scene.RootElement );

			// Use only the hierarchy and transforms for the live join. Stand in for game
			// components without loading addon code or interpreting their properties.
			int nodes = 0, components = 0;
			void Populate( JsonElement data, GameObject parent )
			{
				nodes++;
				var go = new GameObject( true, data.GetProperty( "Name" ).GetString() );
				if ( parent != null ) go.SetParent( parent, false );
				go.LocalPosition = Vector3.Parse( data.GetProperty( "Position" ).GetString() );
				go.LocalRotation = Rotation.Parse( data.GetProperty( "Rotation" ).GetString() );
				go.LocalScale = Vector3.Parse( data.GetProperty( "Scale" ).GetString() );
				foreach ( var _ in data.GetProperty( "Components" ).EnumerateArray() )
				{
					components++;
					go.Components.Create<SimProp>();
				}
				foreach ( var child in data.GetProperty( "Children" ).EnumerateArray() )
					Populate( child, go );
				if ( parent == null )
				{
					go.NetworkSpawn();
					roots.Add( go.Id );
				}
			}

			// Replay the dumped JSON separately. The dump omits sync tables and blob data.
			foreach ( var entry in archive.Entries.Where( x => x.Name.EndsWith( ".json" ) ).OrderBy( x => x.Name ) )
			{
				using var stream = entry.Open();
				using var json = JsonDocument.Parse( stream );
				var root = json.RootElement;
				var id = root.GetProperty( "__guid" ).GetGuid();

				snapshot.NetworkObjects.Add( new ObjectCreateMsg { Guid = id, JsonData = JsonSerializer.SerializeToUtf8Bytes( root ) } );
				Populate( root, null );
			}
			Console.WriteLine( $"Dump {snapshot.NetworkObjects.Count} roots, {nodes} nodes, {components} components" );
			var bs = ByteStream.Create( 1024 );
			try
			{
				bs.Write( InternalMessageType.Packed );
				sim.Host.System.Serialize( new InitialSnapshotResponse { Snapshot = snapshot }, ref bs );
				var packet = Connection.EncodeSnapshot( bs.ToSpan(), count: false );
				Console.WriteLine( $"Dump {bs.Length} B, encoded {packet.Length} B" );
				Assert.IsTrue( bs.ToSpan().SequenceEqual( Connection.Decode( packet ) ) );
			}
			finally
			{
				bs.Dispose();
			}

			MeasureCapture( sim, 31 );
		} );
		var client = sim.Join( 3000 );
		sim.As( client, () =>
		{
			foreach ( var id in roots ) Assert.IsNotNull( client.Scene.Directory.FindByGuid( id ) );
		} );
		Console.WriteLine( $"Live join {client.ToHost.Remote.SnapshotBytes} B decoded {client.ToHost.Remote.SnapshotDecodedBytes} B" );
	}

	[TestMethod]
	[DataRow( "players" )]
	[DataRow( "procedural" )]
	[DataRow( "authored" )]
	[DataRow( "authored", 6000 )]
	[DataRow( "modified", 6000 )]
	[DataRow( "modified" )]
	public void SnapshotJoin( string workload, int count = 1000 )
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_BENCH" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_BENCH=1" );

		using var sim = new NetSimulation();
		using var mount = new SnapshotSceneMount();
		var ids = sim.As( sim.Host, () =>
		{
			var objects = new List<Guid>();
			for ( int i = 0; i < (workload == "players" ? 100 : count); i++ )
			{
				GameObject go;
				if ( workload == "players" )
				{
					go = SerializationScene.SpawnPlayer( new Vector3( i, 0, 0 ) );
					go.Components.Get<SimStats>().DisplayName = $"Player {i}";
				}
				else
				{
					go = new GameObject( true, $"Prop {i}" ) { LocalPosition = new Vector3( i, i * 2, i * 3 ) };
					go.Components.Create<SimProp>();
				}
				objects.Add( go.Id );
			}

			if ( workload is "authored" or "modified" )
			{
				mount.Save( "netsim/benchmark.scene" );
				if ( workload == "modified" )
				{
					for ( int i = 0; i < 900; i++ )
					{
						var prop = Game.ActiveScene.Directory.FindByGuid( objects[i] );
						prop.Name = $"Moved {i}";
						prop.LocalPosition = new Vector3( -i, i, 42 );
					}
				}
			}

			MeasureCapture( sim, 21 );
			return objects;
		} );

		var before = sim.Host.Sent.Bytes;
		var client = sim.Join();
		Console.WriteLine( $"Join {sim.Host.Sent.Bytes - before} B, frame {sim.Frame}" );
		sim.As( client, () =>
		{
			foreach ( var id in ids ) Assert.IsNotNull( client.Scene.Directory.FindByGuid( id ) );
			if ( workload == "modified" )
				Assert.AreEqual( new Vector3( -899, 899, 42 ), client.Scene.Directory.FindByGuid( ids[899] ).LocalPosition );
		} );
	}

	[TestMethod]
	[DataRow( "runs" )]
	[DataRow( "random" )]
	[DataRow( "copies" )]
	[TestCategory( "Slow" )]
	public void LargeSnapshotJoin( string pattern )
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NETSIM_LARGE" ) != "1" )
			Assert.Inconclusive( "set SBOX_NETSIM_LARGE=1" );

		using var sim = new NetSimulation( new NetSimSettings
		{
			Link = new SimLinkSettings { SendRateBytesPerSecond = 5120 * 1024, LatencySeconds = 0.04f }
		} );
		var random = new Random( 42 );
		var expected = new Dictionary<Guid, string>();
		sim.As( sim.Host, () =>
		{
			var buffer = new byte[768 * 1024];
			for ( int i = 0; i < 96; i++ )
			{
				if ( i == 0 || pattern == "random" ) random.NextBytes( buffer );
				var value = pattern == "runs" ? new string( (char)('a' + i % 26), 1024 * 1024 ) : Convert.ToBase64String( buffer );
				var go = SerializationScene.SpawnPlayer( new Vector3( i, 0, 0 ) );
				go.Components.Get<SimStats>().Bio = value;
				expected.Add( go.Id, value );
			}
			MeasureCapture( sim, 5 );
		} );
		var before = sim.Host.Sent.Bytes;
		var client = sim.Join( 3000 );
		Console.WriteLine( $"Join {sim.Host.Sent.Bytes - before} B, frame {sim.Frame}" );
		sim.As( client, () =>
		{
			foreach ( var (id, value) in expected )
				Assert.IsTrue( value == client.Scene.Directory.FindByGuid( id )?.Components.Get<SimStats>()?.Bio, $"Mismatch for {id}" );
		} );
	}
}
