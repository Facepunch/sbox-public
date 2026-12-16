using Sandbox.Network;
using SceneTests;
using System;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Publish the prepared document and exercise the original accessors, including custom bodies.
	/// </summary>
	[TestMethod]
	[DataRow( "[Sync] public int Value { get; set; }" )]
	[DataRow( "[Sync( Flags = SyncFlags.Interpolate )] public int Value { get; set; }" )]
	[DataRow( "int saved; [Sync] public int Value { get => saved; set => saved = value; }" )]
	public void PreparedSyncAccessorsRunAfterPublication( string members )
	{
		var host = new StringTable( "Scripts", true );
		host.SetString( "getter.csx", $"class GetterOwner : Component {{ {members} }}" );
		var client = new StringTable( "Scripts", true );
		Game.Scripting.InitializeNetworking( client, isClient: true );
		ExchangeScripts( host, client, snapshot: true );

		var prepared = Game.Scripting.PrepareNetworkFilesAsync( default ).GetAwaiter().GetResult();
		Assert.IsNotNull( prepared );
		var result = Game.Scripting.LoadNetworkFiles( prepared );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		var component = scene.CreateObject().Components.Create( Game.TypeLibrary.GetType( "GetterOwner" ) );
		var property = component.GetType().GetProperty( "Value" );
		property.SetValue( component, 37 );
		Assert.AreEqual( 37, property.GetValue( component ) );
	}

	/// <summary>
	/// A proxy reads the interpolated value between two received snapshots through its actual CLR property.
	/// </summary>
	[TestMethod]
	public void ScriptSyncGetterInterpolatesReceivedSnapshots()
	{
		const string source = """
			class ScriptMotion : Component
			{
				[Sync( SyncFlags.FromHost | SyncFlags.Interpolate )]
				public float Amount { get; set; }
			}
			""";
		var initial = Game.Scripting.LoadFile( "motion.csx", source.Replace( " | SyncFlags.Interpolate", "" ) );
		Assert.IsTrue( initial.Success, string.Join( "\n", initial.Diagnostics ) );

		// Enabling interpolation by editing only the flags must bind a new getter.
		var loaded = Game.Scripting.LoadFile( "motion.csx", source );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		using var network = new ClientAndHost( Game.TypeLibrary );
		network.BecomeClient();

		var go = new GameObject( scene );
		var component = go.Components.Create( Game.TypeLibrary.GetType( "ScriptMotion" ) );
		go.NetworkSpawn( network.Host );
		Assert.IsTrue( go._net.IsProxy );
		var property = component.GetType().GetProperty( "Amount" )!;
		var get = property.GetMethod!.CreateDelegate<Func<float>>( component );
		var sync = ReflectionQueryCache.SyncProperties( component.GetType() ).Single( x => x.Property.Name == "Amount" );
		var slot = NetworkObject.GetPropertySlot( sync.NameHash, component.Id );
		Assert.IsTrue( go._net.dataTable.IsRegistered( slot ) );
		Assert.IsFalse( go._net.dataTable.HasControl( slot ) );

		var now = Time.NowDouble - Networking.InterpolationTime;
		var halfInterval = Networking.InterpolationTime / 4;
		void Receive( double timestamp, float amount )
		{
			var snapshot = new DeltaSnapshot { Time = timestamp };
			snapshot.AddSerialized( slot, Game.TypeLibrary.ToBytes( amount ) );
			go._net.dataTable.ReadSnapshot( network.Host, snapshot );
		}

		Receive( now - halfInterval, 10f );
		Receive( now + halfInterval, 30f );
		Assert.AreEqual( 20f, get(), 0.01f );

		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: true );
		for ( int i = 0; i < 10_000; i++ )
		{
			get();
		}

		long start = GC.GetAllocatedBytesForCurrentThread();
		float total = 0;
		for ( int i = 0; i < 1000; i++ )
		{
			total += get();
		}
		long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
		Assert.AreEqual( 20000f, total, 10f );
		Assert.AreEqual( 0L, allocated );
	}
}
