using Sandbox.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	private static string PortableScriptBatch( string declaration )
	{
		var padding = Enumerable.Range( 1, 127 ).Select( i => $"public class GroupSpare{i} {{ }}" );
		return declaration + "\n" + string.Join( "\n", padding );
	}

	private static void LoadGroupFile( string file, string source )
	{
		var result = Game.Scripting.LoadFile( file, source );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
	}

	/// <summary>
	/// An addon registers in both type libraries without running hotload. An edit to the primary
	/// migrates both sets of objects and preserves IDs a client received in the original publication.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void AdditiveImagesMigrateTogetherAndKeepNetworkIdentities( bool interrupt )
	{
		const string primary = "public class GroupRoot { public int Saved; public object Peer; }";
		const string child = "public class GroupChild { public int Saved; public object Peer; public int Read() { return Saved; } }";
		LoadGroupFile( "root.csx", primary );
		var rootType = Game.TypeLibrary.GetType( "GroupRoot" ).TargetType;
		var root = Game.Scripting.Run<object>( "return new GroupRoot { Saved = 21 };" );
		int walks = 0;
		bool rejectWalk = interrupt;
		void BeforeWalk()
		{
			walks++;
			if ( rejectWalk )
			{
				rejectWalk = false;
				throw new InvalidOperationException( "Interrupted group walk" );
			}
		}

		scriptPackageLoader.HotloadManager.PreSwap += BeforeWalk;
		try
		{
			LoadGroupFile( "addon.csx", PortableScriptBatch( child ) );
			var childDescription = Game.TypeLibrary.GetType( "GroupChild" );
			var childType = childDescription.TargetType;
			var editorDescription = TypeLibrary.Editor.GetType( "GroupChild" );
			var read = childDescription.GetMethod( "Read" );
			int savedId = childDescription.Identity;
			int typeHash = Game.TypeLibrary.GetTypeIdent( childType );
			int arrayHash = Game.TypeLibrary.GetTypeIdent( childType.MakeArrayType() );
			Assert.AreNotSame( rootType.Assembly, childType.Assembly );
			Assert.AreSame( rootType, Game.TypeLibrary.GetType( "GroupRoot" ).TargetType );
			Assert.AreSame( childType, editorDescription.TargetType );
			Assert.AreEqual( 0, walks );
			var added = Game.Scripting.Run<object>( "return new GroupChild { Saved = 42 };" );
			rootType.GetField( "Peer" ).SetValue( root, added );
			childType.GetField( "Peer" ).SetValue( added, root );
			reloadRoots = [root, added];

			const string edit = "public class GroupRoot { public int Saved; public object Peer; public int Added = 3; }";
			if ( interrupt )
			{
				var rejected = Game.Scripting.LoadFile( "root.csx", edit );
				Assert.IsTrue( rejected.RequiresReload );
				Assert.AreEqual( "Interrupted group walk", Game.Scripting.LastError.Message );
				context.TickScripting();
				Assert.IsFalse( Game.Scripting.RequiresReload );
			}
			else
			{
				LoadGroupFile( "root.csx", edit );
			}

			Assert.AreEqual( interrupt ? 2 : 1, walks );
			var currentRoot = reloadRoots[0];
			var currentChild = reloadRoots[1];
			Assert.AreNotSame( rootType, currentRoot.GetType() );
			Assert.AreNotSame( childType, currentChild.GetType() );
			Assert.AreSame( currentRoot.GetType().Assembly, currentChild.GetType().Assembly );
			Assert.AreSame( currentChild, currentRoot.GetType().GetField( "Peer" ).GetValue( currentRoot ) );
			Assert.AreSame( currentRoot, currentChild.GetType().GetField( "Peer" ).GetValue( currentChild ) );
			Assert.AreEqual( 21, currentRoot.GetType().GetField( "Saved" ).GetValue( currentRoot ) );
			Assert.AreEqual( 42, read.InvokeWithReturn<int>( currentChild ) );
			Assert.AreSame( childDescription, Game.TypeLibrary.GetTypeByIdent( savedId ) );
			Assert.AreSame( editorDescription, TypeLibrary.Editor.GetTypeByIdent( savedId ) );
			Assert.AreSame( currentChild.GetType(), childDescription.TargetType );
			Assert.AreSame( currentChild.GetType(), editorDescription.TargetType );
			Assert.AreEqual( typeHash, Game.TypeLibrary.GetTypeIdent( currentChild.GetType() ) );
			Assert.AreEqual( arrayHash, Game.TypeLibrary.GetTypeIdent( currentChild.GetType().MakeArrayType() ) );
		}
		finally
		{
			scriptPackageLoader.HotloadManager.PreSwap -= BeforeWalk;
		}
	}

	/// <summary>
	/// Only the additive image refers to an incoming package. A conflict retains the full script group
	/// through the package walk, and a later compatible replacement recovers its native storage.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PackageRebindFindsDependenciesInAdditiveImage( bool rejectFirst )
	{
		var originalBase = EmitNativeScriptBase( 1, portable: true );
		using var enroller = EnrollNativeScriptBase( originalBase );
		LoadGroupFile( "root.csx", "public class GroupRoot { public int Saved; public object Peer; }" );
		LoadGroupFile( "addon.csx", PortableScriptBatch( "public class NativeDerivedScript : NativeScriptBase { public int Saved; }" ) );
		var root = Game.Scripting.Run<object>( "return new GroupRoot { Saved = 55 };" );
		var oldType = Game.TypeLibrary.GetType( "NativeDerivedScript" ).TargetType;
		Assert.AreNotSame( root.GetType().Assembly, oldType.Assembly );
		scene = new Scene();
		using var scope = scene.Push();
		var component = scene.CreateObject().Components.Create( Game.TypeLibrary.GetType( "NativeDerivedScript" ) );
		originalBase.GetField( "NativeValue" ).SetValue( component, 21 );
		oldType.GetField( "Saved" ).SetValue( component, 42 );
		root.GetType().GetField( "Peer" ).SetValue( root, component );
		reloadRoots = [root, component];

		void Queue( Type type )
		{
			var name = type.Assembly.GetName();
			scriptPackageLoader.AddAssembly( new LoadedAssembly { Name = name.Name, Version = name.Version, Assembly = type.Assembly } );
		}

		bool fast = HotloadManager.hotload_fast;
		try
		{
			HotloadManager.hotload_fast = false;
			if ( rejectFirst )
			{
				Queue( EmitNativeScriptBase( 2, conflicting: true, portable: true ) );
				scriptPackageLoader.Tick();
				Assert.AreSame( root, reloadRoots[0] );
				Assert.AreSame( component, reloadRoots[1] );
				Assert.AreEqual( 21, originalBase.GetField( "NativeValue" ).GetValue( component ) );
			}

			var replacement = EmitNativeScriptBase( rejectFirst ? 3 : 2, portable: true );
			Queue( replacement );
			scriptPackageLoader.Tick();
			var currentRoot = reloadRoots[0];
			var current = reloadRoots[1];
			Assert.AreSame( replacement, current.GetType().BaseType );
			Assert.AreSame( current.GetType().Assembly, currentRoot.GetType().Assembly );
			Assert.AreSame( current, currentRoot.GetType().GetField( "Peer" ).GetValue( currentRoot ) );
			Assert.AreEqual( 21, replacement.GetField( "NativeValue" ).GetValue( current ) );
			Assert.AreEqual( 42, current.GetType().GetField( "Saved" ).GetValue( current ) );
			Assert.AreEqual( 55, currentRoot.GetType().GetField( "Saved" ).GetValue( currentRoot ) );
			Assert.AreSame( current.GetType(), TypeLibrary.Editor.GetType( "NativeDerivedScript" ).TargetType );
		}
		finally
		{
			HotloadManager.hotload_fast = fast;
		}
	}

	/// <summary>
	/// A failed enrollment leaves the earlier image live. Recovery clears the catalogs of the
	/// interrupted addition and migrates only the images that actually reached the hotloader.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FailedAdditiveEnrollmentCleansBothLibraries( bool failInLibrary )
	{
		LoadGroupFile( "root.csx", "public class GroupRoot { public int Saved; }" );
		reloadRoots = [Game.Scripting.Run<object>( "return new GroupRoot { Saved = 42 };" )];
		var replace = context.ReplaceScriptAssembly;
		AddRegistrationProbes();
		try
		{
			ScriptRegistrationProbeAttribute.FailRegistration = failInLibrary;
			if ( !failInLibrary )
			{
				context.ReplaceScriptAssembly = ( previous, incoming ) =>
				{
					Assert.AreEqual( 0, previous.Length );
					Assert.AreSame( incoming, TypeLibrary.Editor.GetType( "GroupChild" ).TargetType.Assembly );
					throw new InvalidOperationException( "Cannot enroll additive image" );
				};
			}

			var failed = Game.Scripting.LoadFile( "addon.csx", PortableScriptBatch( "[ScriptRegistrationProbe] public class GroupChild {}" ) );
			Assert.IsTrue( failed.RequiresReload );
			StringAssert.Contains( Game.Scripting.LastError.Message, failInLibrary ? "Registration probe failure." : "Cannot enroll additive image" );
		}
		finally
		{
			ScriptRegistrationProbeAttribute.FailRegistration = false;
			context.ReplaceScriptAssembly = replace;
		}

		context.TickScripting();
		Assert.IsFalse( Game.Scripting.RequiresReload );
		Assert.IsNull( Game.TypeLibrary.GetType( "GroupChild" ) );
		Assert.IsNull( TypeLibrary.Editor.GetType( "GroupChild" ) );
		var restored = reloadRoots[0];
		Assert.AreSame( restored.GetType(), Game.TypeLibrary.GetType( "GroupRoot" ).TargetType );
		Assert.AreEqual( 42, restored.GetType().GetField( "Saved" ).GetValue( restored ) );
	}

	/// <summary>
	/// Replacing or disposing scripts while a native package is queued must use one package tick.
	/// Teardown cannot leave either outgoing image or the consolidated image watched.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public void PackageQueueHonorsAdditiveGroupLifetime( bool dispose, bool consolidate )
	{
		var initialPackage = EmitNativeScriptBase( 1 );
		using var enroller = EnrollNativeScriptBase( initialPackage );
		const string root = "public class GroupRoot { public int Saved; }";
		LoadGroupFile( "root.csx", root );
		LoadGroupFile( "addon.csx", PortableScriptBatch( "public class GroupChild { public int Saved; }" ) );
		var first = Game.TypeLibrary.GetType( "GroupRoot" ).TargetType.Assembly;
		var second = Game.TypeLibrary.GetType( "GroupChild" ).TargetType.Assembly;
		Assert.AreNotSame( first, second );
		var live = Game.Scripting.Run<object>( "return new GroupChild { Saved = 42 };" );
		reloadRoots = [live];
		bool fast = HotloadManager.hotload_fast;
		try
		{
			HotloadManager.hotload_fast = false;
			var watchCycle = EmitNativeScriptBase( 2 ).Assembly;
			scriptPackageLoader.AddAssembly( new LoadedAssembly { Name = watchCycle.GetName().Name, Version = watchCycle.GetName().Version, Assembly = watchCycle } );
			scriptPackageLoader.Tick();
			var watched = scriptPackageLoader.HotloadManager.Hotload.WatchedAssemblies;
			Assert.IsTrue( watched.Contains( first ) && watched.Contains( second ) );

			var package = EmitNativeScriptBase( 3 ).Assembly;
			scriptPackageLoader.AddAssembly( new LoadedAssembly { Name = package.GetName().Name, Version = package.GetName().Version, Assembly = package } );

			Assembly replacement = null;
			if ( !dispose || consolidate )
			{
				LoadGroupFile( "root.csx", "public class GroupRoot { public int Saved; public int Added; }" );
				replacement = Game.TypeLibrary.GetType( "GroupRoot" ).TargetType.Assembly;
				var queued = scriptPackageLoader.HotloadManager.Hotload.GetQueuedAssemblyReplacements();
				Assert.AreSame( replacement, queued[first] );
				Assert.AreSame( replacement, queued[second] );
				Assert.AreSame( live, reloadRoots[0] );
			}

			if ( dispose )
			{
				context.Shutdown();
			}

			scriptPackageLoader.Tick();
			Assert.AreSame( package, Game.TypeLibrary.GetType( "NativeScriptBase" ).TargetType.Assembly );
			Assert.IsFalse( watched.Contains( first ) || watched.Contains( second ) );
			if ( dispose )
			{
				Assert.IsFalse( replacement is not null && watched.Contains( replacement ) );
				Assert.IsNull( Game.TypeLibrary.GetType( "GroupChild" ) );
				Assert.IsNull( TypeLibrary.Editor.GetType( "GroupRoot" ) );
				Assert.IsNull( TypeLibrary.Editor.GetType( "GroupChild" ) );
			}
			else
			{
				Assert.IsTrue( watched.Contains( replacement ) );
				Assert.AreSame( replacement, reloadRoots[0].GetType().Assembly );
				Assert.AreEqual( 42, reloadRoots[0].GetType().GetField( "Saved" ).GetValue( reloadRoots[0] ) );
			}
		}
		finally
		{
			HotloadManager.hotload_fast = fast;
		}
	}
}
