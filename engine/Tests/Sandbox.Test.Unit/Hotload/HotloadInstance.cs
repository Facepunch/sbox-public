using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Upgraders;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace HotloadTests;

/// <summary>
/// Behaviour of a <see cref="Sandbox.Hotload"/> instance, rather than what it does to the instances it upgrades.
/// </summary>
[TestClass]
public class HotloadInstanceTest : HotloadFixtureTestBase
{
	private const string EmptyFixture =
		"""
		public class EmptyFixture : IHotloadTestFixture;

		-public class RemovedClass;
		+public class AddedClass;
		""";

	/// <summary>
	/// After a hotload, the most recent replacing assembly must be auto-watched.
	/// </summary>
	[TestMethod]
	public async Task WatchNewAssembly()
	{
		using var fixture = await CreateFixtureAsync( EmptyFixture );
		await fixture.BuildNewAsync();

		var hotload = fixture.CreateHotload();

		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.NewAssembly ) );

		hotload.UpdateReferences();

		Assert.IsTrue( hotload.WatchedAssemblies.Contains( fixture.NewAssembly ) );
	}

	/// <summary>
	/// After a hotload, any replaced assemblies must not be auto-watched.
	/// </summary>
	[TestMethod]
	public async Task DontWatchOldAssembly()
	{
		using var fixture = await CreateFixtureAsync( EmptyFixture );
		await fixture.BuildNewAsync();

		var hotload = fixture.CreateHotload();

		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.OldAssembly ) );

		hotload.UpdateReferences();

		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.OldAssembly ) );
	}

	/// <summary>
	/// After a hotload, any assemblies replaced with null should not be watched.
	/// </summary>
	[TestMethod]
	public async Task UnloadAssembly()
	{
		using var fixture = await CreateFixtureAsync( EmptyFixture );
		await fixture.BuildNewAsync();

		var hotload = fixture.CreateHotload();

		hotload.UpdateReferences();
		hotload.ReplacingAssembly( fixture.NewAssembly, null );
		hotload.UpdateReferences();

		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.OldAssembly ) );
		Assert.IsFalse( hotload.WatchedAssemblies.Contains( fixture.NewAssembly ) );
	}

	/// <summary>
	/// Delegates must not be processed by the DefaultUpgrader, they contain fields that throw when accessed.
	/// </summary>
	[TestMethod]
	public async Task DefaultUpgraderRejectsDelegate()
	{
		using var fixture = await CreateFixtureAsync(
			"""
			public class DefaultUpgraderRejectsDelegate : IHotloadTestFixture;

			public static class StaticHandlerClass
			{
				public static void Handler()
				{
					System.Console.WriteLine( "Hello, world!" );
				}
			}
			""" );

		await fixture.BuildNewAsync();

		var hotload = fixture.CreateHotload();

		hotload.UpdateReferences();

		var deleg = fixture.OldAssembly.GetType( "StaticHandlerClass" )!.GetMethod( "Handler" )!.CreateDelegate<Action>();

		Assert.IsFalse( hotload.GetUpgrader<DefaultUpgrader>().TryUpgradeInstance( deleg, deleg ) );
	}

	private static TypeBuilder CollectibleType( string name, TypeAttributes attributes = TypeAttributes.Public, Type parent = null )
	{
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( name ), AssemblyBuilderAccess.RunAndCollect );
		return assembly.DefineDynamicModule( "Main" ).DefineType( name, attributes, parent );
	}

	private static Type CreateTarget( bool isSealed = false )
	{
		var type = CollectibleType( "Item", isSealed ? TypeAttributes.Public | TypeAttributes.Sealed : TypeAttributes.Public );
		type.DefineField( "Id", typeof( int ), FieldAttributes.Public );
		return type.CreateType();
	}

	private static Type CreateHolder( Type targetType, bool extraReference = false )
	{
		var type = CollectibleType( "Holder" );
		type.DefineField( "Target", targetType, FieldAttributes.Public );
		type.DefineField( "Id", typeof( int ), FieldAttributes.Public );
		if ( extraReference ) type.DefineField( "Other", typeof( object ), FieldAttributes.Public );
		return type.CreateType();
	}

	[DisableAutoCreation]
	private sealed class FieldObserver : SkipUpgrader
	{
		public Action<DefaultUpgrader> Inspect;
		public override bool ShouldProcessType( Type type ) => false;
		protected override void OnHotloadComplete() => Inspect?.Invoke( DefaultUpgrader );
	}

	[TestMethod, DoNotParallelize]
	public void ReuseUnchangedCollectibleFields()
	{
		var hotload = HotloadRunner.Create( new Mono.Cecil.DefaultAssemblyResolver() );
		AssertUnloaded( hotload, WatchHolderAcrossSwaps( hotload ) );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	private static WeakReference WatchHolderAcrossSwaps( Sandbox.Hotload hotload )
	{
		var type = CreateHolder( typeof( object ) );
		var holder = Activator.CreateInstance( type );
		var item = CreateTarget();
		SetField( holder, "Target", Activator.CreateInstance( item ) );
		hotload.WatchInstance( holder );

		// Observe inside each walk so the test doesn't seed the next walk's caches.
		var observer = new FieldObserver();
		hotload.AddUpgrader( observer );
		var lists = new List<(Array InPlace, Array Copy)>();
		observer.Inspect = upgrader => lists.Add( (upgrader.GetFieldsToProcess( type, type, true ), upgrader.GetFieldsToProcess( type, type, false )) );

		for ( var i = 0; i < 2; i++ )
		{
			var next = CreateTarget();
			hotload.ReplacingAssembly( item.Assembly, next.Assembly );
			HotloadRunner.Run( hotload );
			Assert.AreSame( next, GetField( holder, "Target" ).GetType() );
			item = next;
		}

		Assert.AreEqual( 1, lists[0].InPlace.Length );
		Assert.AreEqual( 2, lists[0].Copy.Length );
		Assert.AreSame( lists[0].InPlace, lists[1].InPlace );
		Assert.AreSame( lists[0].Copy, lists[1].Copy );
		observer.Inspect = null;
		hotload.UnwatchInstance( holder );
		return new WeakReference( type );
	}

	/// <summary>
	/// A retained holder cannot accept the next build's version of its declared field type.
	/// The resulting warning must not keep the holder's assembly alive.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( false, false )]
	[DataRow( true, false )] // The whole holder was skippable.
	[DataRow( true, true )] // Only the target field was skippable.
	public void RecheckFieldsWhenTheirTypeIsReplaced( bool sealedTarget, bool extraReference )
	{
		var hotload = HotloadRunner.Create( new Mono.Cecil.DefaultAssemblyResolver() );
		AssertUnloaded( hotload, WatchHolderThroughFieldChange( hotload, sealedTarget, extraReference ) );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	private static WeakReference WatchHolderThroughFieldChange( Sandbox.Hotload hotload, bool sealedTarget, bool extraReference )
	{
		var item = CreateTarget( sealedTarget );
		var type = CreateHolder( item, extraReference );
		var holder = Activator.CreateInstance( type );
		hotload.WatchInstance( holder );
		hotload.ReplacingAssembly( CreateTarget( sealedTarget ).Assembly, item.Assembly );
		HotloadRunner.Run( hotload );

		var target = Activator.CreateInstance( item );
		SetField( holder, "Target", target );
		for ( var i = 0; i < 2; i++ )
		{
			hotload.ReplacingAssembly( item.Assembly, CreateTarget( sealedTarget ).Assembly );
			var result = HotloadRunner.Run( hotload );
			Assert.IsTrue( result.Warnings.Any( x => x.Member == type.GetField( "Target" ) ) );
			Assert.AreSame( target, GetField( holder, "Target" ) );
		}

		hotload.UnwatchInstance( holder );
		return new WeakReference( type );
	}

	[TestMethod]
	public void RecheckFieldsWhenTheirBaseIsReplaced()
	{
		var hotload = HotloadRunner.Create( new Mono.Cecil.DefaultAssemblyResolver() );
		var originalBase = CreateHolder( typeof( object ) );
		var derived = CollectibleType( "RetainedScript", parent: originalBase ).CreateType();
		var holder = Activator.CreateInstance( derived );
		var item = CreateTarget();
		var target = Activator.CreateInstance( item );
		SetField( holder, "Target", target );
		hotload.WatchInstance( holder );
		hotload.ReplacingAssembly( CreateTarget().Assembly, item.Assembly );
		HotloadRunner.Run( hotload );

		// A script that failed to rebuild still has the old base. Its fields must stay untouched.
		hotload.RetainedAssemblies = [derived.Assembly];
		hotload.ReplacingAssembly( originalBase.Assembly, CreateHolder( typeof( object ) ).Assembly );
		hotload.ReplacingAssembly( item.Assembly, CreateTarget().Assembly );
		HotloadRunner.Run( hotload );
		Assert.AreSame( target, GetField( holder, "Target" ) );
	}

	/// <summary>
	/// A temporary script can be on the heap during a package hotload without being part of the swap.
	/// Its type must be collectible afterwards, even when accessed through a framework generic.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( TypeAttributes.Public )]
	[DataRow( TypeAttributes.Public | TypeAttributes.Sealed )]
	public void UnchangedCollectibleTypesUnload( TypeAttributes attributes )
	{
		var hotload = HotloadRunner.Create( new Mono.Cecil.DefaultAssemblyResolver() );
		hotload.ReplacingAssembly( CreateTarget().Assembly, CreateTarget().Assembly );
		AssertUnloaded( hotload, WatchTemporaryInstance( hotload, attributes ) );
	}

	private static void AssertUnloaded( Sandbox.Hotload hotload, WeakReference type )
	{
		for ( var i = 0; type.IsAlive && i < 10; i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( type.IsAlive );
		GC.KeepAlive( hotload );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	private static WeakReference WatchTemporaryInstance( Sandbox.Hotload hotload, TypeAttributes attributes )
	{
		var builder = CollectibleType( "Script", attributes );
		builder.DefineField( "Value", typeof( int ), FieldAttributes.Public );
		var type = builder.CreateType();
		var box = Activator.CreateInstance( typeof( StrongBox<> ).MakeGenericType( type ) );

		hotload.WatchInstance( box );
		var result = HotloadRunner.Run( hotload );
		hotload.UnwatchInstance( box );

		if ( type.IsSealed )
			CollectionAssert.Contains( result.AutoSkippedTypes, type.Name );

		return new WeakReference( type );
	}

	/// <summary>
	/// Stands in for an engine static that reaches game objects, and outlives every version of the game.
	/// </summary>
	private static class EngineStatic
	{
		public static object Root;
	}

	/// <summary>
	/// Neither paths from an engine static nor callback state may keep replaced assemblies loaded.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public void ReplacedAssembliesUnload()
	{
		var hotload = HotloadRunner.Create( new Mono.Cecil.DefaultAssemblyResolver() );
		WatchStatics( hotload, typeof( EngineStatic ) );

		try
		{
			// A version is only named by a path once it has been hotloaded to, so the second is the one to watch
			var replaced = HotloadThroughVersions( hotload, 4 );

			for ( var i = 0; replaced.Any( x => x.IsAlive ) && i < 12; i++ )
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
			}

			Assert.AreEqual( "", string.Join( ", ", replaced.Where( x => x.IsAlive ).Select( x => ((AssemblyLoadContext)x.Target)?.Name ) ), "Replaced versions are still loaded" );
		}
		finally
		{
			EngineStatic.Root = null;
		}

		GC.KeepAlive( hotload );
	}

	// Keep the old assemblies off the stack during collection.
	[MethodImpl( MethodImplOptions.NoInlining )]
	private static WeakReference[] HotloadThroughVersions( Sandbox.Hotload hotload, int versions )
	{
		var compilation = CSharpCompilation.Create( "ReplacedAssembliesUnload",
			[CSharpSyntaxTree.ParseText( """
				public class Item : Sandbox.IHotloadManaged
				{
					public Item Next;

					public void Destroyed( System.Collections.Generic.Dictionary<string, object> state )
					{
						state["next"] = Next;
					}

					public void Created( System.Collections.Generic.IReadOnlyDictionary<string, object> state )
					{
						if ( state["next"] != Next ) throw new System.InvalidOperationException( "Received another item's state" );
					}
				}
				""" )],
			[.. FrameworkReferences.All.Values, MetadataReference.CreateFromFile( typeof( Sandbox.IHotloadManaged ).Assembly.Location )],
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );

		using var image = new MemoryStream();
		Assert.IsTrue( compilation.Emit( image ).Success );

		var replaced = new WeakReference[versions - 1];
		AssemblyLoadContext oldContext = null;
		Assembly oldAssembly = null;

		for ( var i = 0; i < versions; i++ )
		{
			image.Position = 0;
			var context = new AssemblyLoadContext( $"version {i + 1}", isCollectible: true );
			var assembly = context.LoadFromStream( image );

			if ( oldAssembly is null )
			{
				var type = assembly.GetType( "Item" );
				EngineStatic.Root = Activator.CreateInstance( type );
				type.GetField( "Next" ).SetValue( EngineStatic.Root, Activator.CreateInstance( type ) );
				hotload.WatchAssembly( assembly );
			}
			else
			{
				hotload.ReplacingAssembly( oldAssembly, assembly );
				HotloadRunner.Run( hotload );
				Assert.AreSame( assembly, EngineStatic.Root.GetType().Assembly );

				replaced[i - 1] = new WeakReference( oldContext );
				oldContext.Unload();
			}

			(oldContext, oldAssembly) = (context, assembly);
		}

		return replaced;
	}
}
