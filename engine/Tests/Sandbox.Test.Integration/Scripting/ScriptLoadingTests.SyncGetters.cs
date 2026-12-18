using Sandbox.Network;
using SceneTests;
using System;
using System.Linq;
using System.Threading;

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
	public void ScriptSyncGetterInterpolatesReceivedSnapshots() =>
		WithInterpolatedSyncGetter( get => Assert.AreEqual( 20f, get(), 0.01f ) );

	/// <summary>
	/// Reading an interpolated value every frame allocates nothing.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void ScriptSyncGetterInterpolatesWithoutAllocating() => WithInterpolatedSyncGetter( get =>
	{
		float total = 0;
		AssertScriptSettles( "An interpolated script getter", () =>
		{
			total = 0;
			for ( int i = 0; i < 1000; i++ )
			{
				total += get();
			}
		} );
		Assert.AreEqual( 20000f, total, 10f );
	} );

	/// <summary>
	/// Script bodies start out interpreted, which boxes the values they return, and Breen compiles the ones called often
	/// in the background. Sleeping between passes gives that time to finish when the machine is busy.
	/// </summary>
	private static void AssertScriptSettles( string what, Action pass ) =>
		Allocations.AssertSettles( what, pass, beforePass: static () => Thread.Sleep( 1 ) );

	/// <summary>
	/// Runs <paramref name="test"/> with a proxy's getter, halfway between received snapshots of 10 and 30.
	/// </summary>
	private void WithInterpolatedSyncGetter( Action<Func<float>> test )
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

		test( get );
	}
}
