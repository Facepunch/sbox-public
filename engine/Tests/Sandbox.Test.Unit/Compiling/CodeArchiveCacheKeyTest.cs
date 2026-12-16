using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace CompilingTests;

/// <summary>
/// A disk entry is reusable only when the source, policy, and resolved references match.
/// </summary>
[TestClass]
public class CodeArchiveCacheKeyTest
{
	/// <summary>
	/// Show the addon short name while keeping its full identity in the 128-bit build hash.
	/// </summary>
	[TestMethod]
	public void ReadablePortableFileNames()
	{
		static string ForAssembly( string name ) => CodeArchiveCacheKey.Create( [1], name, true, false, false, false, [] );
		var menu = ForAssembly( "package.local.menu" );
		Assert.IsTrue( System.Text.RegularExpressions.Regex.IsMatch( menu, @"\Amenu\.[0-9a-f]{32}\z" ) );
		Assert.AreNotEqual( menu, ForAssembly( "package.other.menu" ) );
		foreach ( var name in new[] { "package.CON", "package.a/b", "package." } )
		{
			var key = ForAssembly( name );
			Assert.IsTrue( key.StartsWith( "addon.", StringComparison.Ordinal ) );
			Assert.IsTrue( AssemblyCacheLayout.EntryName.IsMatch( $"{key}.dll" ) );
		}
	}

	static string Key( byte[] bytes, bool whitelist = true, bool allowUnsafe = false, bool hotload = false, bool upgrade = false, params PortableExecutableReference[] references )
	{
		return CodeArchiveCacheKey.Create( bytes, "package.test", whitelist, allowUnsafe, hotload, upgrade, references );
	}

	/// <summary>
	/// Settings deliberately left out of a published archive must still invalidate the DLL.
	/// </summary>
	[TestMethod]
	public void SourceAndPolicyInvalidate()
	{
		byte[] archive = [1, 2, 3];
		var key = Key( archive );
		Assert.AreEqual( key, Key( [1, 2, 3] ) );
		Assert.AreNotEqual( key, Key( [1, 2, 4] ) );
		Assert.AreNotEqual( key, Key( archive, whitelist: false ) );
		Assert.AreNotEqual( key, Key( archive, allowUnsafe: true ) );
		Assert.AreNotEqual( key, Key( archive, hotload: true ) );
		Assert.AreNotEqual( key, Key( archive, upgrade: true ) );
	}

	[TestMethod]
	public async Task ClientOptimizesDebugArchiveWithoutChangingSymbols()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new() };
		archive.References.Add( "Sandbox.System" );
		archive.References.Add( "Sandbox.Engine" );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			#if DEBUG
			public class DebugBranch {}
			#endif
			""", path: "Game.cs" ) );
		var bytes = archive.Serialize();

		async Task<string> Build( bool optimize )
		{
			using var group = new CompileGroup( "test" ) { OptimizeArchives = optimize };
			var compiler = group.GetOrCreateCompiler( archive.CompilerName );
			compiler.PrepareCacheKey = true;
			compiler.UpdateFromArchive( new CodeArchive( bytes ), bytes );
			Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );

			var assembly = System.Reflection.Assembly.Load( compiler.Output.AssemblyData );
			Assert.IsNotNull( assembly.GetType( "DebugBranch" ) );
			var debug = assembly.GetCustomAttribute<System.Diagnostics.DebuggableAttribute>();
			Assert.IsNotNull( debug );
			Assert.AreEqual( !optimize, debug.IsJITOptimizerDisabled );
			Assert.IsNotNull( compiler.Output.CacheKey );
			return compiler.Output.CacheKey;
		}

		Assert.AreNotEqual( await Build( false ), await Build( true ) );
	}

	/// <summary>
	/// Copies of a dependency share a key across installs. Changed constants or aliases don't.
	/// </summary>
	[TestMethod]
	public void ResolvedDependencyIsPortableAndContentSensitive()
	{
		static byte[] Emit( int value, int version = 1 )
		{
			var tree = CSharpSyntaxTree.ParseText( $"[assembly: System.Reflection.AssemblyVersion( \"{version}.0.0.0\" )] public static class Dependency {{ public const int Value = {value}; }}" );
			var compilation = CSharpCompilation.Create( "package.dependency", [tree], [MetadataReference.CreateFromFile( typeof( object ).Assembly.Location )],
				new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary, deterministic: true ) );
			using var stream = new MemoryStream();
			Assert.IsTrue( compilation.Emit( stream ).Success );
			return stream.ToArray();
		}

		var bytes = Emit( 1 );
		var reference = MetadataReference.CreateFromImage( bytes, filePath: "a/dependency.dll" );
		var moved = MetadataReference.CreateFromImage( bytes, filePath: "b/dependency.dll" );
		var changed = MetadataReference.CreateFromImage( Emit( 2 ), filePath: "a/dependency.dll" );
		var key = Key( [1], references: [reference] );
		Assert.AreEqual( key, Key( [1], references: [moved] ) );
		Assert.AreNotEqual( key, Key( [1], references: [MetadataReference.CreateFromImage( Emit( 1, version: 2 ) )] ) );
		Assert.AreNotEqual( key, Key( [1], references: [changed] ) );
		Assert.AreNotEqual( key, Key( [1], references: [reference.WithAliases( ImmutableArray.Create( "other" ) )] ) );
	}

	/// <summary>
	/// A release built on one machine hits when compiled from the same source in another directory.
	/// </summary>
	[TestMethod]
	public async Task SeedMatchesRelocatedSource()
	{
		var root = Directory.CreateTempSubdirectory();
		try
		{
			Compiler Create( CompileGroup group, string name )
			{
				var location = root.CreateSubdirectory( name );
				File.WriteAllText( Path.Combine( location.FullName, "Game.cs" ), """
					public static class Game
					{
						public static string Source() => Path();
						static string Path( [System.Runtime.CompilerServices.CallerFilePath] string path = "" ) => path;
					}
					""" );
				var compiler = group.CreateCompiler( "test", location.FullName, new() { ReleaseMode = Compiler.ReleaseMode.Release } );
				compiler.UseAbsoluteSourcePaths = false;
				return compiler;
			}

			using var build = new CompileGroup( "Build" );
			var seed = Create( build, "build" );
			seed.PrepareCacheKey = true;
			Assert.IsTrue( await build.BuildAsync(), build.BuildResult.BuildDiagnosticsString() );
			Assert.IsNotNull( seed.Output.CacheKey );
			var image = System.Reflection.Assembly.Load( seed.Output.AssemblyData );
			Assert.AreEqual( "Game.cs", image.GetType( "Game" ).GetMethod( "Source" ).Invoke( null, null ) );
			using var pe = new PEReader( new MemoryStream( seed.Output.AssemblyData ) );
			var symbols = pe.ReadDebugDirectory().Single( x => x.Type == DebugDirectoryEntryType.EmbeddedPortablePdb );
			using var pdb = pe.ReadEmbeddedPortablePdbDebugDirectoryData( symbols );
			var reader = pdb.GetMetadataReader();
			Assert.IsFalse( reader.Documents.Any( x => reader.GetString( reader.GetDocument( x ).Name ).Contains( root.FullName, StringComparison.OrdinalIgnoreCase ) ) );

			using var install = new CompileGroup( "Install" );
			var local = Create( install, "install" );
			var shipped = root.CreateSubdirectory( "shipped" ).FullName;
			AssemblyDiskCache.Write( shipped, seed.Output.CacheKey, seed.Output.AssemblyData );
			local.DiskCache = new AssemblyDiskCache( shipped, null );
			Assert.IsTrue( await install.BuildAsync(), install.BuildResult.BuildDiagnosticsString() );
			CollectionAssert.AreEqual( seed.Output.AssemblyData, local.Output.AssemblyData );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Builds that retain absolute paths are keyed by them, so the same source elsewhere misses.
	/// </summary>
	[TestMethod]
	public async Task AbsoluteProjectPathsKeyedByLocation()
	{
		var root = Directory.CreateTempSubdirectory();
		try
		{
			async Task<string> Key( string folder, bool absolute )
			{
				var location = root.CreateSubdirectory( folder );
				File.WriteAllText( Path.Combine( location.FullName, "Game.cs" ), "public class Game {}" );
				using var group = new CompileGroup( folder );
				var compiler = group.CreateCompiler( "test", location.FullName, new() );
				compiler.UseAbsoluteSourcePaths = absolute;
				compiler.PrepareCacheKey = true;
				Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
				return compiler.Output.CacheKey;
			}

			Assert.AreEqual( await Key( "a", false ), await Key( "b", false ) );
			Assert.AreNotEqual( await Key( "a", true ), await Key( "b", true ) );
			Assert.AreNotEqual( await Key( "a", false ), await Key( "a", true ) );
			Assert.AreEqual( await Key( "a", true ), await Key( "a", true ) );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// A build that must produce a cache key fails when its archive has unmapped absolute paths.
	/// </summary>
	[TestMethod]
	public async Task NonportableArchiveFailsKeyedBuild()
	{
		using var group = new CompileGroup( "Nonportable" );
		var compiler = group.GetOrCreateCompiler( "nonportable" );
		var archive = new CodeArchive { CompilerName = compiler.Name, Configuration = new() };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "global using System;", path: "/old/build/Usings.cs", encoding: System.Text.Encoding.UTF8 ) );
		compiler.UpdateFromArchive( archive );
		compiler.PrepareCacheKey = true;
		Assert.IsFalse( await group.BuildAsync() );
		Assert.IsInstanceOfType<InvalidOperationException>( compiler.Output.Exception );
	}
}
