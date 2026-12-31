using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Upgraders;
using System;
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

	/// <summary>
	/// A temporary script can be on the heap during a package hotload without being part of the swap.
	/// Its type must be collectible afterwards, even when accessed through a framework generic.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[DataRow( TypeAttributes.Public )]
	[DataRow( TypeAttributes.Public | TypeAttributes.Sealed )]
	public async Task UnchangedCollectibleTypesUnload( TypeAttributes attributes )
	{
		using var fixture = await CreateFixtureAsync( EmptyFixture );
		await fixture.BuildNewAsync();
		var hotload = fixture.CreateHotload();
		hotload.IncludeTypeTimings = false;

		var type = WatchTemporaryInstance( hotload, attributes );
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
		var assembly = AssemblyBuilder.DefineDynamicAssembly( new AssemblyName( "TemporaryScript" ), AssemblyBuilderAccess.RunAndCollect );
		var builder = assembly.DefineDynamicModule( "Main" ).DefineType( "Script", attributes );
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

		// Off as in the editor, because type timings name the last version replaced until the next hotload
		hotload.IncludeTypeTimings = false;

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
