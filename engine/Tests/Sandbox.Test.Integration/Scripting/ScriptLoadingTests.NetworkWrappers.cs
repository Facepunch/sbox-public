using Sandbox.Diagnostics;
using Sandbox.Network;
using SceneTests;
using System;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Static overloads share a name but must use distinct wire identities. A struct, a string,
	/// and an integer must arrive in the same argument slots that the client supplied.
	/// </summary>
	[TestMethod]
	public void WrappedRpcRoundTripsOverloads()
	{
		var result = Game.Scripting.LoadFile( "overloads.csx", """
			public class ScriptOverloads : Component
			{
				public static readonly int[] Numbers = new int[2];
				public static readonly string[] Labels = new string[1];
				public static readonly Vector3[] Positions = new Vector3[1];

				[Rpc.Host] public static void Send( int number ) { Numbers[0] = number; }
				[Rpc.Host] public static void Send( string label, Vector3 position, int number )
				{
					Labels[0] = label;
					Positions[0] = position;
					Numbers[1] = number;
				}
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();
		var type = Game.TypeLibrary.GetType( "ScriptOverloads" ).TargetType;
		var single = type.GetMethod( "Send", [typeof( int )] ).CreateDelegate<Action<int>>();
		var mixed = type.GetMethod( "Send", [typeof( string ), typeof( Vector3 ), typeof( int )] )
			.CreateDelegate<Action<string, Vector3, int>>();
		var numbers = (int[])type.GetField( "Numbers" ).GetValue( null );
		var labels = (string[])type.GetField( "Labels" ).GetValue( null );
		var positions = (Vector3[])type.GetField( "Positions" ).GetValue( null );
		var position = new Vector3( 1.5f, -2, 100 );

		peers.Host.Messages.Clear();
		single( 9 );
		mixed( "remote", position, -17 );
		Assert.AreEqual( 2, peers.Host.Messages.Count );
		CollectionAssert.AreEqual( new[] { 0, 0 }, numbers );
		Assert.IsNull( labels[0] );

		peers.BecomeHost();
		peers.ProcessMessages();
		CollectionAssert.AreEqual( new[] { 9, -17 }, numbers );
		Assert.AreEqual( "remote", labels[0] );
		Assert.AreEqual( position, positions[0] );
	}

	/// <summary>
	/// The network timeline shows a script RPC's argument values as it's sent and received.
	/// </summary>
	[TestMethod]
	public void ScriptRpcArgumentsAreLogged()
	{
		var result = Game.Scripting.LoadFile( "logged.csx", """
			public class ScriptLoggedRpc : Component
			{
				[Rpc.Host] public static void Send( string label, int number ) { }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();
		var send = Game.TypeLibrary.GetType( "ScriptLoggedRpc" ).TargetType.GetMethod( "Send" ).CreateDelegate<Action<string, int>>();

		var since = DevTools.NetworkLog.Timestamp;
		DevTools.CollectFor( "network", 30 );
		peers.Host.Messages.Clear();
		send( "remote", -17 );
		peers.BecomeHost();
		peers.ProcessMessages();

		var events = new System.Collections.Generic.List<DevTools.NetworkLog.Entry>();
		DevTools.NetworkLog.CopyTimeline( events, since );
		var calls = events.Where( e => e.Kind == DevTools.NetworkLog.Kind.Rpc && e.Name == "ScriptLoggedRpc.Send" ).ToArray();
		CollectionAssert.AreEqual( new[] { true, false }, calls.Select( e => e.Outbound ).ToArray() );
		foreach ( var call in calls )
			Assert.AreEqual( "label=\"remote\", number=-17", call.Value );
	}

	/// <summary>
	/// Both calls cross the wire. Only an unrestricted RPC may run for the client on the host.
	/// The rejected call must leave the next call and the host's own permissions intact.
	/// </summary>
	[TestMethod]
	[DataRow( "HostOnly" )]
	[DataRow( "OwnerOnly" )]
	public void WrappedRpcChecksRemoteCaller( string permission )
	{
		var source = $$"""
			public class ScriptPermissions : Component
			{
				public static readonly int[] Counts = new int[2];
				[Rpc.Host( NetFlags.{{permission}} )] public static void Restricted() { Counts[0]++; }
				[Rpc.Host] public static void Open() { Counts[1]++; }
			}
			""";
		// Changing only the flags must replace the previously unrestricted wrapper.
		var initial = Game.Scripting.LoadFile( "permissions.csx", source.Replace( $"( NetFlags.{permission} )", "" ) );
		Assert.IsTrue( initial.Success, string.Join( "\n", initial.Diagnostics ) );
		var result = Game.Scripting.LoadFile( "permissions.csx", source );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();
		var type = Game.TypeLibrary.GetType( "ScriptPermissions" ).TargetType;
		var restricted = type.GetMethod( "Restricted" ).CreateDelegate<Action>();
		var open = type.GetMethod( "Open" ).CreateDelegate<Action>();
		var counts = (int[])type.GetField( "Counts" ).GetValue( null );

		peers.Host.Messages.Clear();
		restricted();
		open();
		Assert.AreEqual( 2, peers.Host.Messages.Count );
		CollectionAssert.AreEqual( new[] { 0, 0 }, counts );

		peers.BecomeHost();
		peers.ProcessMessages();
		CollectionAssert.AreEqual( new[] { 0, 1 }, counts );
		Assert.IsFalse( Rpc.Calling );
		restricted();
		CollectionAssert.AreEqual( new[] { 1, 1 }, counts );
	}

	/// <summary>
	/// Two components share the same RPC wrapper. The client may only change the one it owns,
	/// and the original method receives the remote caller's identity.
	/// </summary>
	[TestMethod]
	public void WrappedRpcUsesEachReceiversOwner()
	{
		var result = Game.Scripting.LoadFile( "owners.csx", """
			public class ScriptOwned : Component
			{
				public Guid LastCaller;
				public int Total;
				[Rpc.Host( NetFlags.OwnerOnly )]
				public void Add( int amount ) { Total += amount; LastCaller = Rpc.Caller.Id; }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();
		var description = Game.TypeLibrary.GetType( "ScriptOwned" );
		var hostOwned = new GameObject( scene ).Components.Create( description );
		var clientOwned = new GameObject( scene ).Components.Create( description );
		hostOwned.GameObject.NetworkSpawn( peers.Host );
		clientOwned.GameObject.NetworkSpawn( peers.Client );
		var type = description.TargetType;
		var add = type.GetMethod( "Add" );
		var total = type.GetField( "Total" );
		var caller = type.GetField( "LastCaller" );

		peers.BecomeClient();
		peers.Host.Messages.Clear();
		add.CreateDelegate<Action<int>>( hostOwned )( 12 );
		add.CreateDelegate<Action<int>>( clientOwned )( 34 );
		Assert.AreEqual( 2, peers.Host.Messages.Count );
		Assert.AreEqual( 0, total.GetValue( clientOwned ) );

		peers.BecomeHost();
		peers.ProcessMessages();
		Assert.AreEqual( 0, total.GetValue( hostOwned ) );
		Assert.AreEqual( Guid.Empty, caller.GetValue( hostOwned ) );
		Assert.AreEqual( 34, total.GetValue( clientOwned ) );
		Assert.AreEqual( peers.Client.Id, caller.GetValue( clientOwned ) );
	}

	/// <summary>
	/// A proxy cannot write host-controlled state, even via a script call. A snapshot runs the
	/// authored setter exactly once and leaves the property protected afterwards.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void WrappedSyncGuardsProxyWrites( bool fromScript )
	{
		var result = Game.Scripting.LoadFile( "proxy.csx", """
			public class ScriptProxy : Component
			{
				private int saved;
				public int Writes;
				[Sync( SyncFlags.FromHost )] public int Score
				{
					get => saved;
					set { Writes++; saved = value; }
				}
				public void SetScore( int value ) => Score = value;
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();
		var go = new GameObject( scene );
		var component = go.Components.Create( Game.TypeLibrary.GetType( "ScriptProxy" ) );
		go.NetworkSpawn( peers.Host );
		Assert.IsTrue( go._net.IsProxy );
		var type = component.GetType();
		var property = type.GetProperty( "Score" );
		var get = property.GetMethod.CreateDelegate<Func<int>>( component );
		var set = (fromScript ? type.GetMethod( "SetScore" ) : property.SetMethod).CreateDelegate<Action<int>>( component );
		var writes = type.GetField( "Writes" );
		var sync = ReflectionQueryCache.SyncProperties( type ).Single( x => x.Property.Name == "Score" );
		var slot = NetworkObject.GetPropertySlot( sync.NameHash, component.Id );
		Assert.IsTrue( go._net.dataTable.IsRegistered( slot ) );
		Assert.IsFalse( go._net.dataTable.HasControl( slot ) );
		int before = (int)writes.GetValue( component );

		set( 10 );
		Assert.AreEqual( 0, get() );
		Assert.AreEqual( before, writes.GetValue( component ) );

		var snapshot = new DeltaSnapshot { Time = Time.NowDouble };
		snapshot.AddSerialized( slot, Game.TypeLibrary.ToBytes( 42 ) );
		go._net.dataTable.ReadSnapshot( peers.Host, snapshot );
		Assert.AreEqual( 42, get() );
		Assert.AreEqual( before + 1, writes.GetValue( component ) );

		set( 99 );
		Assert.AreEqual( 42, get() );
		Assert.AreEqual( before + 1, writes.GetValue( component ) );
	}

	/// <summary>
	/// A syntactically valid edit with an unsupported networking signature fails before publication.
	/// Existing components and their retained delegates must continue to run.
	/// </summary>
	[TestMethod]
	[DataRow( "[Rpc.Host, Rpc.Owner] public void Unsupported() { }", "SCR_WRAP" )]
	[DataRow( "[Rpc.Host] public int Unsupported() => 1;", "SCR_WRAP" )]
	[DataRow( "[Rpc.Broadcast] public void Unsupported( ref int value ) { value++; }", "SCR_WRAP" )]
	[DataRow( "[Sync] public static int Unsupported { get; set; }", "SCR_TYPE" )]
	[DataRow( "[Sync] public int Unsupported => 2;", "SCR_WRAP" )]
	[DataRow( "[Sync] public int this[int i] { get => 0; set { } }", "SCR_WRAP" )]
	public void WrappedInvalidEditLeavesComponentLive( string invalid, string code )
	{
		const string source = """
			public class ScriptLastGood : Component
			{
				[Sync] public int Score { get; set; }
				[Rpc.Host] public void Step() { Score++; }
			}
			""";
		var result = Game.Scripting.LoadFile( "rollback.csx", source );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		var component = new GameObject( scene ).Components.Create( Game.TypeLibrary.GetType( "ScriptLastGood" ) );
		var type = component.GetType();
		var get = type.GetProperty( "Score" ).GetMethod.CreateDelegate<Func<int>>( component );
		var step = type.GetMethod( "Step" ).CreateDelegate<Action>( component );
		step();
		Assert.AreEqual( 1, get() );

		var edit = Game.Scripting.LoadFile( "rollback.csx", source.Replace( "Score++; }", "Score += 10; }\n" + invalid ) );
		Assert.IsFalse( edit.Published );
		Assert.IsTrue( edit.Diagnostics.Any( x => x.Code == code && x.FilePath == "rollback.csx" && (code != "SCR_WRAP" || x.Line == 5) ), string.Join( "\n", edit.Diagnostics.Select( x => $"{x.Code} {x.FilePath}({x.Line}) {x.Message}" ) ) );
		Assert.AreSame( type, Game.TypeLibrary.GetType( "ScriptLastGood" ).TargetType );
		step();
		Assert.AreEqual( 2, get() );
	}

	/// <summary>
	/// Anonymous chunks do not participate in file replication.
	/// </summary>
	[TestMethod]
	[DataRow( "public int Score { get; set; }" )]
	[DataRow( "public int this[int i] { get => 0; set { } }" )]
	public void AnonymousNetworkingRequiresNamedFiles( string member )
	{
		var source = $"class AnonymousSync : Component {{ [Sync] {member} }}";
		Assert.IsFalse( Game.Scripting.Load( source ) );
		StringAssert.Contains( Game.Scripting.LastError.Message, "requires a named script file" );
		Assert.IsNull( Game.TypeLibrary.GetType( "AnonymousSync" ) );
	}

	/// <summary>
	/// A module that publishes files cannot also accept an unreplicated anonymous chunk.
	/// </summary>
	[TestMethod]
	public void NamedFilesExcludeAnonymousNetworking()
	{
		var result = Game.Scripting.LoadFile( "first.csx", "class ScriptNamedFirst : Component {}" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		Assert.ThrowsException<InvalidOperationException>( () =>
			Game.Scripting.Load( "class AnonymousSync : Component { [Sync] public int Score { get; set; } }" ) );
		Assert.IsNull( Game.TypeLibrary.GetType( "AnonymousSync" ) );
	}

	/// <summary>
	/// Rpc.Resume logs exceptions from the body. A fatal script guard must still reach the caller.
	/// </summary>
	[TestMethod]
	public void RpcCannotSwallowLoopGuard()
	{
		var result = Game.Scripting.LoadFile( "guard.csx", """
			public class ScriptGuard : Component
			{
				[Rpc.Host] public static void Run() { while ( true ) {} }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		var type = Game.TypeLibrary.GetType( "ScriptGuard" ).TargetType;
		var run = type.GetMethod( "Run" ).CreateDelegate<Action>();
		var error = Assert.ThrowsException<Breen.ScriptException>( run );
		Assert.AreEqual( "SCR_LOOP", error.Code );
	}

	/// <summary>
	/// A caught setter exception must still stop the caller when the loop guard fires.
	/// </summary>
	[TestMethod]
	public void SyncCannotSwallowLoopGuard()
	{
		var result = Game.Scripting.LoadFile( "setter.csx", """
			public class GuardedSetter : Component
			{
				[Sync] public int Score { get => 0; set { while ( true ) {} } }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		var component = new GameObject( scene ).Components.Create( Game.TypeLibrary.GetType( "GuardedSetter" ) );
		var set = component.GetType().GetProperty( "Score" ).SetMethod.CreateDelegate<Action<int>>( component );
		var error = Assert.ThrowsException<Breen.ScriptException>( () => set( 1 ) );
		Assert.AreEqual( "SCR_LOOP", error.Code );
	}

	/// <summary>
	/// Both non-component receivers must use RPC filters and resume the authored setter on the right instance.
	/// </summary>
	[TestMethod]
	[DataRow( "GameObject", "" )]
	[DataRow( "GameObjectSystem", "public NetworkReceiver( Scene scene ) : base( scene ) { }" )]
	public void WrappedNonComponentReceivers( string baseType, string constructor )
	{
		var result = Game.Scripting.LoadFile( "receiver.csx", $$"""
			public class NetworkReceiver : {{baseType}}
			{
				{{constructor}}
				[Sync( SyncFlags.Interpolate )] public float Score { get; set; }
				[Rpc.Host] public void Add( float amount ) { Score += amount; }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		var description = Game.TypeLibrary.GetType( "NetworkReceiver" );
		var type = description.TargetType;
		var receiver = baseType == "GameObject" ? Activator.CreateInstance( type ) : scene.GetSystemByType( description );
		Assert.IsNotNull( receiver );

		var add = type.GetMethod( "Add" ).CreateDelegate<Action<float>>( receiver );
		var get = type.GetProperty( "Score" ).GetMethod.CreateDelegate<Func<float>>( receiver );
		using ( Rpc.FilterExclude( static _ => true ) )
		{
			add( 5 );
		}

		Assert.AreEqual( 0f, get() );
		add( 7 );
		Assert.AreEqual( 7f, get() );
	}

	/// <summary>
	/// Profiling a borrowed script frame uses the registered RPC identity and still executes the body.
	/// </summary>
	[TestMethod]
	public void ScriptRpcRecordsItsProfileScope()
	{
		var result = Game.Scripting.LoadFile( "profile.csx", """
			public class ProfiledScript
			{
				public static readonly int[] Calls = new int[1];
				[Rpc.Host] public static void Run() { Calls[0]++; }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		var type = Game.TypeLibrary.GetType( "ProfiledScript" ).TargetType;
		var run = type.GetMethod( "Run" ).CreateDelegate<Action>();
		var recording = Profiler.StartCapture( float.PositiveInfinity, collector: false );
		try
		{
			run();
		}
		finally
		{
			Profiler.StopCapture();
		}

		Assert.AreEqual( 1, ((int[])type.GetField( "Calls" ).GetValue( null ))[0] );
		var capture = recording.GetAwaiter().GetResult();
		var site = capture.Sites.Single( x => x.Name == "RPC.ProfiledScript.Run" );
		Assert.AreEqual( 1, capture.Spans.Count( span => span.ScopeId == site.Id ) );
	}
}
