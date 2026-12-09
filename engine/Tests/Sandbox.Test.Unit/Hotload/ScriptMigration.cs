using Sandbox.Engine;
using Sandbox.Internal;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace HotloadTests;

/// <summary>
/// Rebind a live Breen module and a compiled C# dependency in the same reference walk.
/// </summary>
[TestClass, DoNotParallelize]
public class ScriptMigration : HotloadFixtureTestBase
{
	private sealed class FixtureManager : HotloadManager
	{
		internal FixtureManager( Hotload hotload )
		{
			Hotload = hotload;
		}
	}

	/// <summary>
	/// A separately published script file owns a cold static, file state and a bound callback.
	/// Each must survive consolidation with the first file when its C# dependency changes.
	/// </summary>
	[TestMethod]
	[DataRow( "state" )]
	[DataRow( "control" )]
	[DataRow( "primary" )]
	[DataRow( "generic" )]
	[DataRow( "array" )]
	[DataRow( "unrelated" )]
	[DataRow( "typed" )]
	[DataRow( "callback" )]
	[DataRow( "static" )]
	public async Task RebindLiveScripts( string path )
	{
		var parent = path == "generic" ? " : Parent<int>" : "";
		using var fixture = await CreateFixtureAsync( $$"""
			public class Parent<T>
			{
				protected virtual int Read() => 42;
			}
			public class ReloadHost{{parent}}
			{
			-	public int Generation() => 1;
			+	public int Generation() => 2;
			}
			internal class Root : IHotloadTestFixture
			{
				internal object Listener;
				internal object Owner;
				internal object Local;
				internal System.Delegate Callback;
			}
			""" );
		await fixture.BuildNewAsync();

		using var manager = new FixtureManager( fixture.CreateHotload() );
		using var packageResolver = new PackageAssemblyResolver();
		if ( path == "array" )
			manager.AssemblyResolver = packageResolver;

		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );
		library.AddAssembly( fixture.OldAssembly, true );

		var previous = GlobalContext.Current;
		var context = new GlobalContext { TypeLibrary = library };
		GlobalContext.Current = context;
		context.ReplaceScriptAssembly = ( outgoing, incoming ) =>
		{
			manager.ReplaceScriptAssemblies( outgoing, incoming );
			return null;
		};

		var scripts = context.Scripting;
		try
		{
			// The first publication uses the module's primary host. Later additions get their own.
			if ( path is not ("primary" or "unrelated") )
			{
				Assert.IsTrue( scripts.LoadFile( "anchor.csx", "class Anchor : ReloadHost { }" ).Success, scripts.LastError?.ToString() );
			}

			var cold = path == "static" ? "class Cold { public static readonly int Initial = Next(); }" : "";
			var loaded = scripts.LoadFile( "listener.csx", $$"""
				object held = null;
				void Remember( object item ) { held = item; }
				object Recall() { return held; }
				int count = 10;
				int Next() { return ++count; }
				class Listener {{(path == "unrelated" ? "" : ": ReloadHost")}}
				{
					{{(path == "unrelated" ? "int Generation() => 1;" : "")}}
					public int Hits;
					public int Dispatch() { Hits++; return Next() + Generation(); }
					public System.Func<int> Bind() { return Dispatch; }
					public System.Func<int> BindArray()
					{
						var items = new Listener[1];
						items[0] = this;
						int offset = 0;
						return () => items[0].Dispatch() + ++offset;
					}
					public int Forward( Listener target ) { return target.Dispatch(); }
					public System.Func<Listener, int> BindTyped() { return Forward; }
				}
				{{cold}}
				""" );
			Assert.IsTrue( loaded.Success, string.Join( "\n", loaded.Diagnostics ) );

			var root = fixture.OldInstance;
			var listener = scripts.Run<object>( "return new Listener();" );
			SetField( root, "Listener", listener );

			var local = scripts.CreateStore();
			if ( path == "state" )
			{
				SetField( root, "Owner", scripts );
				SetField( root, "Local", local );
				scripts.Globals.Set( "saved", listener );
				local.Set( "saved", listener );
				local.Set<string>( "empty", null );
				var remember = scripts.CreateScript( "Remember(item);" );
				Assert.IsTrue( remember.With( "item", listener ).Run(), remember.LastError?.ToString() );
				Assert.AreSame( listener, scripts.Run<object>( "return Recall();" ) );

				// This object is reachable exclusively through Breen.
				scripts.Globals.Set( "sole", scripts.Run<object>( "return new Listener { Hits = 44 };" ) );
			}

			var bind = path switch
			{
				"array" or "unrelated" => "BindArray",
				"typed" => "BindTyped",
				"callback" or "primary" => "Bind",
				_ => null
			};

			if ( bind is not null )
				SetField( root, "Callback", listener.GetType().GetMethod( bind ).Invoke( listener, null ) );

			int Dispatch()
			{
				if ( bind is "Bind" or "BindArray" )
					return ((Func<int>)GetField( root, "Callback" ))();

				var target = GetField( root, "Listener" );
				if ( path == "typed" )
					return (int)((Delegate)GetField( root, "Callback" )).DynamicInvoke( target );

				return (int)target.GetType().GetMethod( "Dispatch" ).Invoke( target, null );
			}

			Assert.AreEqual( bind == "BindArray" ? 13 : 12, Dispatch() );
			Assert.AreEqual( bind == "BindArray" ? 15 : 13, Dispatch() );

			library.RemoveAssembly( fixture.OldAssembly );

			// Compare the protected members used to compile the rebind with those used to validate it.
			var resolver = new TypeLibraryScriptResolver( library ) { IncomingAssemblies = [fixture.NewAssembly] };
			var incoming = new List<MemberInfo>();
			resolver.GetBaseMembers( fixture.GetType( "ReloadHost" ), incoming );

			HotloadResult result;
			using ( context.PrepareScriptHotload( [fixture.NewAssembly], manager ) )
			{
				result = manager.Hotload.UpdateReferences();

				library.AddAssembly( fixture.NewAssembly, true );
				context.OnHotload();
			}

			resolver.IncomingAssemblies = [];
			var registered = new List<MemberInfo>();
			resolver.GetBaseMembers( fixture.GetType( "ReloadHost" ), registered );
			Assert.IsFalse( incoming.Except( registered ).Any(), "Rebinding granted base members that registration subsequently revoked." );

			Assert.IsFalse( result.NoAction );
			foreach ( var entry in result.Entries )
				Console.WriteLine( $"{entry}\n{entry.Exception}" );

			root = fixture.Instance;
			var migrated = GetField( root, "Listener" );
			if ( path == "unrelated" )
			{
				Assert.AreSame( listener, migrated );
				Assert.AreEqual( 17, Dispatch() );
				Assert.AreEqual( 19, Dispatch() );
				Assert.AreEqual( 0, result.Entries.Count, string.Join( "\n", result.Entries ) );
				return;
			}

			Assert.AreSame( fixture.NewAssembly, migrated.GetType().BaseType.Assembly );
			if ( path == "state" )
			{
				Assert.AreSame( migrated, scripts.Globals.Get<object>( "saved" ) );
				Assert.AreSame( migrated, local.Get<object>( "saved" ) );
				Assert.IsNull( local.Get<string>( "empty" ) );
				Assert.AreSame( migrated, scripts.Run<object>( "return Recall();" ) );
				var sole = scripts.Globals.Get<object>( "sole" );
				Assert.AreSame( migrated.GetType(), sole.GetType() );
				Assert.AreEqual( 44, sole.GetType().GetField( "Hits" ).GetValue( sole ) );
			}

			Assert.AreEqual( 2, migrated.GetType().GetField( "Hits" ).GetValue( migrated ) );
			if ( path == "static" )
			{
				Assert.AreEqual( 13, scripts.Run<int>( "return Cold.Initial;" ) );
			}
			else
			{
				Assert.AreEqual( bind == "BindArray" ? 18 : 15, Dispatch() );
				Assert.AreEqual( bind == "BindArray" ? 20 : 16, Dispatch() );
				Assert.AreEqual( 4, migrated.GetType().GetField( "Hits" ).GetValue( migrated ) );
			}

			Assert.AreEqual( 0, result.Entries.Count, string.Join( "\n", result.Entries ) );
		}
		finally
		{
			scripts.Dispose();
			library.Dispose();
			GlobalContext.Current = previous;
		}
	}
}
