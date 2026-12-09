using Sandbox.Network;
using SceneTests;
using System;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Script getters can forward ordinary values to a native sync hook. Authored hooks and
	/// expressions that can change C# dynamic dispatch retain the original wrapper.
	/// </summary>
	[TestMethod]
	[DataRow( "[Sync] public int Value { get; set; }", "int", 1, 0 )]
	[DataRow( "[Sync( Flags = SyncFlags.Interpolate )] public int Value { get; set; }", "int", 1, 0 )]
	[DataRow( "[HostSync, Sync( SyncFlags.FromHost )] public int Value { get; set; }", "int", 1, 1 )]
	[DataRow( "[Sync] public dynamic Value { get; set; }", "dynamic", 0, 1 )]
	[DataRow( "dynamic saved; [Sync] public int Value { get => saved; set => saved = value; }", "int", 0, 1 )]
	[DataRow( "protected new T __sync_GetValue<T>( WrappedPropertyGet<T> data ) => data.Value; [Sync] public int Value { get; set; }", "int", 0, 1 )]
	public void GeneratedSyncGetterUsesTheResolvedHook( string members, string type, int bridgeCalls, int wrappedCalls )
	{
		var host = new StringTable( "Scripts", true );
		host.SetString( "getter.csx", $"class GetterOwner : Component {{ {members} }}" );
		var client = new StringTable( "Scripts", true );
		Game.Scripting.InitializeNetworking( client, isClient: true );
		ExchangeScripts( host, client, snapshot: true );

		var prepared = Game.Scripting.PrepareNetworkFilesAsync( default ).GetAwaiter().GetResult();
		Assert.IsNotNull( prepared );
		var source = prepared.Generated["getter.csx"];
		Assert.AreEqual( bridgeCalls, source.Split( $"__sync_GetValue<{type}>" ).Length - 1 );
		Assert.AreEqual( wrappedCalls, source.Split( $"new global::Sandbox.WrappedPropertyGet<{type}>" ).Length - 1 );
		Assert.AreEqual( bridgeCalls + wrappedCalls, source.Split( $"new global::Sandbox.WrappedPropertySet<{type}>" ).Length - 1 );
	}

	/// <summary>
	/// A proxy reads the interpolated value between two received snapshots through its actual CLR property.
	/// </summary>
	[TestMethod]
	public void ScriptSyncGetterInterpolatesReceivedSnapshots()
	{
		var loaded = Game.Scripting.LoadFile( "motion.csx", """
			class ScriptMotion : Component
			{
				[Sync( SyncFlags.FromHost | SyncFlags.Interpolate )]
				public float Amount { get; set; }
			}
			""" );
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
	}
}
