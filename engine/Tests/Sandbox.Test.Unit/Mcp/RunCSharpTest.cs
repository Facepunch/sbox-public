using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

namespace McpTests;

/// <summary>
/// run_csharp compiles a method body with the usual namespaces imported.
/// </summary>
[TestClass]
public class RunCSharpTest
{
	static Assembly[] LoadedAssemblies() => AppDomain.CurrentDomain.GetAssemblies()
		.Where( x => !x.IsDynamic && !x.GetName().Name.StartsWith( "sbox-mcp-script-", StringComparison.Ordinal ) )
		.DistinctBy( x => x.GetName().Name )
		.ToArray();

	[TestMethod]
	public void GenericCollectionsAreImported()
	{
		var assemblies = LoadedAssemblies();

		var bytes = Editor.Mcp.ScriptTools.Compile( "var list = new List<int> { 1 }; return list.Count;", assemblies, CancellationToken.None );

		Assert.IsTrue( bytes.Length > 0 );
	}

	[TestMethod]
	public void RepeatedCompilesReuseCachedMetadataReferences()
	{
		var assemblies = LoadedAssemblies();
		var coreAssembly = typeof( object ).Assembly;

		var firstRef = Editor.Mcp.ScriptTools.GetMetadataReference( coreAssembly );
		Assert.IsNotNull( firstRef );

		for ( int i = 0; i < 5; i++ )
		{
			var bytes = Editor.Mcp.ScriptTools.Compile( $"var n = {i}; return new List<int> {{ n }}.Count;", assemblies, CancellationToken.None );
			Assert.IsTrue( bytes.Length > 0 );
		}

		var secondRef = Editor.Mcp.ScriptTools.GetMetadataReference( coreAssembly );
		Assert.AreSame( firstRef, secondRef, "Repeated compiles should reuse the cached MetadataReference per Assembly." );
	}

	[TestMethod]
	public void ConcurrentCompilesShareCachedMetadataReferencesSafely()
	{
		var assemblies = LoadedAssemblies();

		var results = new byte[4][];
		Parallel.For( 0, results.Length, i =>
		{
			results[i] = Editor.Mcp.ScriptTools.Compile( $"return {i} + 1;", assemblies, CancellationToken.None );
		} );

		foreach ( var bytes in results )
		{
			Assert.IsTrue( bytes.Length > 0 );
		}
	}

	[TestMethod]
	public void CollectibleAssemblyLoadContextUnloadsAfterCompile()
	{
		var baseAssemblies = LoadedAssemblies();
		var (alcRef, asmRef) = CompileAgainstCollectibleAssembly( baseAssemblies );

		for ( int i = 0; i < 20 && (alcRef.IsAlive || asmRef.IsAlive); i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
		}

		Assert.IsFalse( asmRef.IsAlive, "MetadataReference cache must not keep a collectible Assembly alive after unload." );
		Assert.IsFalse( alcRef.IsAlive, "MetadataReference cache must not prevent a collectible AssemblyLoadContext from unloading." );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static (WeakReference AlcRef, WeakReference AsmRef) CompileAgainstCollectibleAssembly( Assembly[] baseAssemblies )
	{
		var coreRef = Editor.Mcp.ScriptTools.GetMetadataReference( typeof( object ).Assembly );
		Assert.IsNotNull( coreRef );

		var helperCompilation = CSharpCompilation.Create(
			$"McpCollectibleHelper_{Guid.NewGuid():N}",
			[CSharpSyntaxTree.ParseText( "public static class CollectibleMarker { public const int Value = 42; }" )],
			[coreRef],
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );

		using var helperStream = new MemoryStream();
		var emit = helperCompilation.Emit( helperStream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		helperStream.Position = 0;

		var alc = new AssemblyLoadContext( "McpCollectibleUnloadTest", isCollectible: true );
		var collectibleAssembly = alc.LoadFromStream( helperStream );

		var withCollectible = new Assembly[baseAssemblies.Length + 1];
		Array.Copy( baseAssemblies, withCollectible, baseAssemblies.Length );
		withCollectible[^1] = collectibleAssembly;

		var cachedRef = Editor.Mcp.ScriptTools.GetMetadataReference( collectibleAssembly );
		Assert.IsNotNull( cachedRef );

		var bytes = Editor.Mcp.ScriptTools.Compile( "return CollectibleMarker.Value;", withCollectible, CancellationToken.None );
		Assert.IsTrue( bytes.Length > 0 );

		var alcRef = new WeakReference( alc, trackResurrection: true );
		var asmRef = new WeakReference( collectibleAssembly, trackResurrection: true );

		alc.Unload();
		return (alcRef, asmRef);
	}
}
