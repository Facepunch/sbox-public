using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SceneTests;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// The delegates are bound once. Include a nested RPC, multiple arguments and an excluded recipient.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void NetworkWrappersAllocateNothingPerCall( bool connected )
	{
		var result = Game.Scripting.LoadFile( "allocation.csx", """
			public class ScriptAllocationProbe : Component
			{
				[Sync] public int Value { get; set; }
				[Rpc.Host] public void Add( int first, int second ) { Value += first + second; }
				[Rpc.Host] public void Step() { Add( 1, 2 ); }
				public string Label;
				public Vector3 Point;
				[Rpc.Host] public void Record( string label, Vector3 point ) { Label = label; Point = point; }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = connected ? new ClientAndHost( Game.TypeLibrary ) : null;
		peers?.BecomeHost();
		var go = new GameObject( scene );
		var component = go.Components.Create( Game.TypeLibrary.GetType( "ScriptAllocationProbe" ) );
		if ( connected )
		{
			go.NetworkSpawn();
		}
		var type = component.GetType();
		var property = type.GetProperty( "Value" );
		var get = property.GetMethod.CreateDelegate<Func<int>>( component );
		var set = property.SetMethod.CreateDelegate<Action<int>>( component );
		var step = type.GetMethod( "Step" ).CreateDelegate<Action>( component );
		var record = type.GetMethod( "Record" ).CreateDelegate<Action<string, Vector3>>( component );
		var point = new Vector3( 1, 2, 3 );

		// Finish fixture collection before warming the delegates and their compiled script bodies.
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: true );
		const int warmup = 10_000;
		for ( int i = 0; i < warmup; i++ )
		{
			set( i );
			step();
			record( "warmup", point );
			Assert.AreEqual( i + 3, get() );
		}

		long start = GC.GetAllocatedBytesForCurrentThread();
		for ( int i = 0; i < 1000; i++ )
		{
			set( get() + 1 );
		}
		long sync = GC.GetAllocatedBytesForCurrentThread() - start;
		start = GC.GetAllocatedBytesForCurrentThread();
		for ( int i = 0; i < 1000; i++ )
		{
			step();
			record( "measured", point );
		}
		long rpc = GC.GetAllocatedBytesForCurrentThread() - start;
		long rejected;
		using ( Rpc.FilterExclude( static _ => true ) )
		{
			step();
			start = GC.GetAllocatedBytesForCurrentThread();
			for ( int i = 0; i < 1000; i++ )
			{
				step();
			}
			rejected = GC.GetAllocatedBytesForCurrentThread() - start;
		}
		Assert.AreEqual( warmup + 4002, get() );
		Assert.AreEqual( "measured", type.GetField( "Label" ).GetValue( component ) );
		Assert.AreEqual( point, type.GetField( "Point" ).GetValue( component ) );
		Assert.AreEqual( 0L, sync + rpc + rejected, $"Sync {sync}, RPC {rpc}, rejected {rejected}" );
	}

	/// <summary>
	/// A remote call reaches the registered script method by its wire identity and preserves argument order.
	/// </summary>
	[TestMethod]
	public void ScriptRpcRoundTripsToHost()
	{
		var result = Game.Scripting.LoadFile( "remote.csx", """
			public class ScriptRemoteProbe : Component
			{
				public static readonly int[] Total = new int[1];
				[Rpc.Host] public static void Send( int count, float scale ) { Total[0] = (int)(count * scale); }
			}
			""" );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeClient();
		var type = Game.TypeLibrary.GetType( "ScriptRemoteProbe" ).TargetType;
		var send = type.GetMethod( "Send" ).CreateDelegate<Action<int, float>>();
		var total = (int[])type.GetField( "Total" ).GetValue( null );
		peers.Host.Messages.Clear();
		send( 21, 2.0f );
		Assert.AreEqual( 0, total[0] );
		Assert.AreEqual( 1, peers.Host.Messages.Count );
		peers.BecomeHost();
		peers.ProcessMessages();
		Assert.AreEqual( 42, total[0] );
	}

	/// <summary>
	/// Interpreted network scripts can pass an authored string literal to a StringToken parameter.
	/// </summary>
	[TestMethod]
	public void NetworkScriptPassesStringTokenLiteral()
	{
		var loaded = Game.Scripting.LoadFile( "token.csx", """
			class TokenTool : Component
			{
				[Sync] public int State { get; set; }
				public static uint Read( int offset, StringToken token ) => token.Value;
				public static uint Run() => Read(
					0,
					"ui.click" );
				public int AfterToken;
			}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.AreEqual( new StringToken( "ui.click" ).Value, Game.Scripting.Run<uint>( "return TokenTool.Run();" ) );
		var field = Game.TypeLibrary.GetType( "TokenTool" ).TargetType.GetField( "AfterToken" );
		Assert.AreEqual( 8, field.GetCustomAttribute<Sandbox.Internal.SourceLocationAttribute>().Line );
	}

	/// <summary>
	/// A network refresh sends the updated value of an existing script component after host bindings change.
	/// </summary>
	[TestMethod]
	[DataRow( "[Sync] public int Value { get; set; }" )]
	[DataRow( "int saved; [Sync] public int Value { get => saved; set => saved = value; }" )]
	[DataRow( "int saved; [Sync] public int Value { get { return saved; } set { saved = value; } }" )]
	public void SyncAccessorsSurviveBindingInvalidation( string declaration )
	{
		var loaded = Game.Scripting.LoadFile( "tool.csx", $"class ScriptTool : Component {{ {declaration} }}" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		scene = new Scene();
		using var scope = scene.Push();
		using var network = new ClientAndHost( Game.TypeLibrary );
		network.BecomeHost();

		var go = new GameObject( scene );
		var component = go.Components.Create( Game.TypeLibrary.GetType( "ScriptTool" ) );
		go.NetworkSpawn();

		var property = component.GetType().GetProperty( "Value" );
		var get = property.GetMethod.CreateDelegate<Func<int>>( component );
		var set = property.SetMethod.CreateDelegate<Action<int>>( component );
		set( 1 );
		Assert.AreEqual( 1, get() );
		go.Network.Refresh( go );

		Game.Scripting.InvalidateBindings();
		Assert.AreEqual( 1, get() );
		set( 2 );
		Assert.AreEqual( 2, get() );
		go.Network.Refresh( go );

		var sync = ReflectionQueryCache.SyncProperties( component.GetType() ).Single( x => x.Property.Name == "Value" );
		var slot = NetworkObject.GetPropertySlot( sync.NameHash, component.Id );
		Assert.AreEqual( 2, Game.TypeLibrary.FromBytes<int>( go._net.LocalSnapshotState.Lookup[slot].Value ) );
	}

	/// <summary>
	/// A scripted sync getter can throw its own exception when read.
	/// </summary>
	[TestMethod]
	public void SyncGetterCanThrowFromExpressionBody()
	{
		const string source = """
			class ScriptTool : Component
			{
				[Sync] public int Value { get => throw new Exception( "getter offline" ); set {} }
			}
			""";
		var loaded = Game.Scripting.LoadFile( "tool.csx", source );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		scene = new Scene();
		var component = new GameObject( scene ).Components.Create( Game.TypeLibrary.GetType( "ScriptTool" ) );
		var property = component.GetType().GetProperty( "Value" );
		var error = Assert.ThrowsException<TargetInvocationException>( () => property.GetValue( component ) );
		StringAssert.Contains( error.InnerException.Message, "getter offline" );
	}

	/// <summary>
	/// Syntax errors identify the original companion file.
	/// </summary>
	[TestMethod]
	[DataRow( "broken.csx" )]
	[DataRow( "../broken" )]
	public void NetworkBatchErrorsKeepOriginalLocations( string path )
	{
		const string source = "\nclass Invalid { public int = ; }";
		var result = Game.Scripting.LoadFiles( new Dictionary<string, string>
		{
			["network.csx"] = "class NetworkMarker : Component { [Sync] public int Value { get; set; } }",
			[path] = source
		} );
		Assert.IsFalse( result.Published );
		var error = result.Diagnostics.First( error => error.Code == "CS1001" );
		Assert.AreEqual( path, error.FilePath );
		Assert.AreEqual( 2, error.Line );
		Assert.AreEqual( source.IndexOf( '=' ), error.Start );
		Assert.AreEqual( error.Start, error.Column );
	}

	/// <summary>
	/// Large authored scripts keep startup and function locations without duplicating their padding.
	/// </summary>
	[TestMethod]
	public void NetworkWrappingDoesNotDuplicateSourcePadding()
	{
		var source = "/*" + new string( ' ', 40_000 ) + "*/\n" + """
			class LargeNet : Component { [Sync] public int Value { get; set; } }
			[Global] int LargeStarts = 0;
			LargeStarts++;
			int ReadLarge() { return LargeStarts; }
			""";
		var loaded = Game.Scripting.LoadFile( "large.csx", source );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.AreEqual( 1, Game.Scripting.Run<int>( "return ReadLarge();" ) );
		var location = Game.TypeLibrary.GetType( "LargeNet" ).GetAttribute<Sandbox.Internal.SourceLocationAttribute>();
		Assert.AreEqual( "large.csx", location.Path );
		Assert.AreEqual( 2, location.Line );
		var failed = Game.Scripting.LoadFile( "large.csx", source + "\nthrow new Exception(\"original line\");" );
		Assert.IsTrue( failed.Published );
		var error = failed.Diagnostics.Single();
		Assert.AreEqual( "large.csx", error.FilePath, error.ToString() );
		Assert.AreEqual( 6, error.Line );
	}

	/// <summary>
	/// Wrapped members keep authored navigation, documentation and component update subscriptions.
	/// </summary>
	[TestMethod]
	public void NetworkWrappingKeepsAuthoredMetadata()
	{
		const string path = "metadata.csx";
		var loaded = Game.Scripting.LoadFile( path, """
			class MetadataProbe : Component
			{
				/// <summary>
				/// A replicated value.
				/// </summary>
				[Sync] public int Value { get; set; }
				public int FollowingField;
				[Rpc.Host] public void SetValue( int value ) { Value = value; }
				protected override void OnUpdate() {}
				protected override void OnFixedUpdate() {}
				protected override void OnPreRender() {}
			}
			/// <summary>
			/// Use <c>Next</c>.
			/// </summary>
			class Next {}
			""" );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

		var type = Game.TypeLibrary.GetType( "MetadataProbe" ).TargetType;
		Assert.IsTrue( typeof( Sandbox.Internal.IUpdateSubscriber ).IsAssignableFrom( type ) );
		Assert.IsTrue( typeof( Sandbox.Internal.IFixedUpdateSubscriber ).IsAssignableFrom( type ) );
		Assert.IsTrue( typeof( Sandbox.Internal.IPreRenderSubscriber ).IsAssignableFrom( type ) );

		var value = type.GetProperty( "Value" );
		Assert.AreEqual( "A replicated value.", value.GetCustomAttribute<DescriptionAttribute>().Value );
		var next = Game.TypeLibrary.GetType( "Next" ).TargetType;
		Assert.AreEqual( "Use Next.", next.GetCustomAttribute<DescriptionAttribute>().Value );

		CheckLocation( type, 1 );
		CheckLocation( value, 6 );
		CheckLocation( type.GetField( "FollowingField" ), 7 );
		CheckLocation( type.GetMethod( "SetValue" ), 8 );
		CheckLocation( type.GetMethod( "OnUpdate", BindingFlags.Instance | BindingFlags.NonPublic ), 9 );
		CheckLocation( next, 16 );

		static void CheckLocation( MemberInfo member, int expectedLine )
		{
			var location = member.GetCustomAttribute<Sandbox.Internal.SourceLocationAttribute>();
			Assert.AreEqual( path, location.Path, member.Name );
			Assert.AreEqual( expectedLine, location.Line, member.Name );
		}
	}

	/// <summary>
	/// Large authored files load and run with or without networking attributes.
	/// </summary>
	[TestMethod]
	[DataRow( "" )]
	[DataRow( "[Sync]" )]
	public void LargeAuthoredFilesLoadWithAndWithoutNetworkWrapping( string attribute )
	{
		var source = "/*" + new string( ' ', 70_000 ) + $$"""
			*/ class LargeAuthoredComponent : Component { {{attribute}} public int Value { get; set; } }
			[Global] int LargeAuthoredValue = 42;
			""";
		var result = Game.Scripting.LoadFile( "large-authored.csx", source );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		Assert.IsTrue( result.Published );
		Assert.IsNotNull( Game.TypeLibrary.GetType( "LargeAuthoredComponent" ) );
		Assert.AreEqual( 42, Game.Scripting.Globals.Get<int>( "LargeAuthoredValue" ) );
	}

	/// <summary>
	/// Qualified attribute trivia does not bypass the RPC wrapper's recipient filter.
	/// </summary>
	[TestMethod]
	[DataRow( "Rpc.Broadcast" )]
	[DataRow( "Rpc . Broadcast" )]
	[DataRow( "Sandbox /* namespace */ . Rpc . Broadcast" )]
	public void NetworkingAttributeTriviaPreservesRpcFiltering( string attribute )
	{
		var source = $$"""
			public class FilteredScriptRpc : Component
			{
				public int Calls;
				[{{attribute}}] public void Call() { Calls++; }
			}
			""";
		var loaded = Game.Scripting.LoadFile( "filtered-rpc.csx", source );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		scene = new Scene();
		var description = Game.TypeLibrary.GetType( "FilteredScriptRpc" );
		var component = new GameObject( scene ).Components.Create( description );
		var type = component.GetType();
		var call = type.GetMethod( "Call" ).CreateDelegate<Action>( component );

		using ( Rpc.FilterExclude( _ => true ) )
		{
			call();
		}

		Assert.AreEqual( 0, type.GetField( "Calls" ).GetValue( component ) );
		call();
		Assert.AreEqual( 1, type.GetField( "Calls" ).GetValue( component ) );
	}

	/// <summary>
	/// Named scripts preserve startup behavior and invoke the network callbacks through their original members.
	/// </summary>
	[TestMethod]
	[DataRow( "Broadcast" )]
	[DataRow( "Host" )]
	[DataRow( "Owner" )]
	public void WrappedSyncAndRpcRunThroughNamedFileLoading( string rpcMode )
	{
		var source = $$"""
			[Global] int NetworkStarts = 0;
			NetworkStarts++;
			public class WrappedNetworkComponent : Component
			{
				/// <summary>
				/// Replicated count.
				/// </summary>
				[Sync] public int Value { get; set; }
				public Guid LastCaller { get; set; }
				[Rpc.{{rpcMode}}] public void Add(int amount) { Value += amount; LastCaller = Rpc.Caller.Id; }
			}
			""";
		var loaded = Game.Scripting.LoadFile( "wrapped-network.csx", source );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "NetworkStarts" ) );

		scene = new Scene();
		var description = Game.TypeLibrary.GetType( "WrappedNetworkComponent" );
		var component = new GameObject( scene ).Components.Create( description );
		var type = component.GetType();
		var property = type.GetProperty( "Value" );
		Assert.IsNotNull( property.GetCustomAttributes( typeof( SyncAttribute ), false ).SingleOrDefault() );
		Assert.AreEqual( "Replicated count.", ((DescriptionAttribute)property.GetCustomAttributes( typeof( DescriptionAttribute ), false ).Single()).Value );
		var setter = property.SetMethod.CreateDelegate<Action<int>>( component );
		var getter = property.GetMethod.CreateDelegate<Func<int>>( component );
		var rpc = type.GetMethod( "Add" ).CreateDelegate<Action<int>>( component );
		setter( 10 );
		rpc( 5 );
		Assert.AreEqual( 15, getter() );
		Assert.AreEqual( Connection.Local.Id, type.GetProperty( "LastCaller" ).GetValue( component ) );

		var command = Game.Scripting.CreateScript( "Target.Add(7); return Target.Value;" );
		command.SetArgument( "Target", component );
		Assert.AreEqual( 22, command.RunAndReturn<int>() );
		Assert.IsNull( command.LastError, command.LastError?.Message );

		var unchanged = Game.Scripting.LoadFile( "wrapped-network.csx", source );
		Assert.IsTrue( unchanged.Success, string.Join( "\n", unchanged.Diagnostics ) );
		Assert.IsFalse( unchanged.Published );
		Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "NetworkStarts" ) );
		Assert.AreEqual( 22, getter() );

		reloadRoots = [component];
		var edited = Game.Scripting.LoadFile( "wrapped-network.csx", source.Replace( "Value += amount;", "Value += amount * 2;" ) );
		Assert.IsTrue( edited.Success, string.Join( "\n", edited.Diagnostics ) );
		component = (Component)reloadRoots[0];
		property = component.GetType().GetProperty( "Value" );
		getter = property.GetMethod.CreateDelegate<Func<int>>( component );
		rpc = component.GetType().GetMethod( "Add" ).CreateDelegate<Action<int>>( component );
		rpc( 1 );
		Assert.AreEqual( 24, getter() );
		Assert.AreEqual( 2, Game.Scripting.Globals.Get<int>( "NetworkStarts" ) );

		var rejected = Game.Scripting.LoadFile( "wrapped-network.csx", source.Replace( "Value += amount;", "Value += ;" ) );
		Assert.IsFalse( rejected.Success );
		Assert.IsFalse( rejected.Published );
		rpc( 1 );
		Assert.AreEqual( 26, getter() );
		Assert.AreEqual( 2, Game.Scripting.Globals.Get<int>( "NetworkStarts" ) );

		var unrelated = Game.Scripting.LoadFile( "other.csx", "int OtherValue() { return 1; }" );
		Assert.IsTrue( unrelated.Success, string.Join( "\n", unrelated.Diagnostics ) );
		component = (Component)reloadRoots[0];
		getter = component.GetType().GetProperty( "Value" ).GetMethod.CreateDelegate<Func<int>>( component );
		rpc = component.GetType().GetMethod( "Add" ).CreateDelegate<Action<int>>( component );
		rpc( 1 );
		Assert.AreEqual( 28, getter() );
		Assert.AreEqual( 2, Game.Scripting.Globals.Get<int>( "NetworkStarts" ) );

		Assert.IsTrue( Game.Scripting.LoadFiles( new Dictionary<string, string>() ).Success );
		Assert.IsNull( Game.TypeLibrary.GetType( "WrappedNetworkComponent" ) );
	}

	/// <summary>
	/// Wrapping one file preserves script-only binding and unchanged startup in the rest of the module.
	/// </summary>
	[TestMethod]
	[DataRow( "companion.csx" )]
	[DataRow( "companion" )]
	[DataRow( "C:/scripts/companion.csx" )]
	[DataRow( "../companion.csx" )]
	public void NetworkWrappingPreservesOtherScriptFiles( string companionPath )
	{
		var sources = new Dictionary<string, string>
		{
			["startup"] = "[Global] int CompanionStarts = 0; CompanionStarts++;",
			[companionPath] = "int GetSeed() { return 3; } public class Companion { public int Read() { return GetSeed(); } }",
			["network.csx"] = """
				#define NETWORK_TEST
				#if NETWORK_TEST
				public class WrappedPeer : Component
				{
					[Sync] public int Value { get; set; }
					public int Read() { return new Companion().Read(); }
				}
				#endif
				"""
		};
		var loaded = Game.Scripting.LoadFiles( sources );
		Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );
		Assert.AreEqual( 3, Game.Scripting.Run<int>( "return new Companion().Read();" ) );
		Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "CompanionStarts" ) );
		var location = Game.TypeLibrary.GetType( "WrappedPeer" ).GetAttribute<Sandbox.Internal.SourceLocationAttribute>();
		Assert.AreEqual( "network.csx", location.Path );
		Assert.AreEqual( 3, location.Line );

		sources["network.csx"] = sources["network.csx"].Replace( "new Companion().Read()", "new Companion().Read() + 1" );
		var edited = Game.Scripting.LoadFiles( sources );
		Assert.IsTrue( edited.Success, string.Join( "\n", edited.Diagnostics ) );
		Assert.AreEqual( 1, Game.Scripting.Globals.Get<int>( "CompanionStarts" ) );
	}

	/// <summary>
	/// Ordinary companion types keep their authored source identity and edits when a networking
	/// target in the same batch needs their declarations for semantic analysis.
	/// </summary>
	[TestMethod]
	public void NetworkWrappingReusesDeclarationCompanions()
	{
		const string path = "folder/ordinary source";
		var sources = new Dictionary<string, string>
		{
			[path] = "\r\n// Companion value.\r\npublic class PlainPeer : Component { public static int Read() => 3; }",
			["network.csx"] = "public class SyncedPeer : PlainPeer { [Sync] public int Level { get; set; } }"
		};

		var initial = Game.Scripting.LoadFiles( sources );
		Assert.IsTrue( initial.Success, string.Join( "\n", initial.Diagnostics ) );
		var peer = Game.TypeLibrary.GetType( "SyncedPeer" ).TargetType;
		var location = Game.TypeLibrary.GetType( peer.BaseType ).GetAttribute<Sandbox.Internal.SourceLocationAttribute>();
		Assert.AreEqual( path, location.Path );
		Assert.AreEqual( 3, location.Line );

		sources[path] = sources[path].Replace( "=> 3", "=> 7" );
		var edit = Game.Scripting.LoadFiles( sources );
		Assert.IsTrue( edit.Success, string.Join( "\n", edit.Diagnostics ) );
		Assert.AreEqual( 7, Game.Scripting.Run<int>( "return PlainPeer.Read();" ) );
	}

	/// <summary>
	/// A directive inside a companion can override the authored path and line for a script diagnostic.
	/// </summary>
	[TestMethod]
	public void NetworkWrappingKeepsCompanionDirectives()
	{
		var result = Game.Scripting.LoadFiles( new Dictionary<string, string>
		{
			["ordinary"] = "#pragma warning disable CS0168\r\n#line default\r\n#line 92 \"workshop/original.csx\"\r\n#error Broken companion\r\npublic class PlainPeer { }",
			["network.csx"] = "class NetworkMarker : Component { [Sync] public int Value { get; set; } }"
		} );

		Assert.IsFalse( result.Published );
		var error = result.Diagnostics.Single( diagnostic => diagnostic.Code == "CS1029" );
		Assert.AreEqual( "workshop/original.csx", error.FilePath );
		Assert.AreEqual( 92, error.Line );
	}
}
