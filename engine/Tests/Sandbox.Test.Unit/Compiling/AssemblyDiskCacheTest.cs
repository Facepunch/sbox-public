using System;
using System.IO;

namespace CompilingTests;

/// <summary>
/// Exercise real compiler results through both stores without using an installed game's cache.
/// </summary>
[TestClass]
public class AssemblyDiskCacheTest
{
	DirectoryInfo root;
	string Dll => Path.Combine( root.FullName, "package.test.dll" );
	string Archive => Path.ChangeExtension( Dll, ".cll" );
	string Local => Path.Combine( root.FullName, "local" );

	/// <summary>
	/// Give each test its own cache and simple project.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		root = Directory.CreateTempSubdirectory();
		File.WriteAllText( Path.Combine( root.FullName, "Game.cs" ), "public class Game {}" );
	}

	/// <summary>
	/// Remove the temporary files after the compilers have released them.
	/// </summary>
	[TestCleanup]
	public void Cleanup() => root.Delete( true );

	/// <summary>
	/// Extra source alone must not replace the shipped DLL, even if an earlier client cached it.
	/// </summary>
	[TestMethod]
	public async Task SandboxIgnoresLeftoverSources()
	{
		var original = await Build( null );
		original.WritePrecompiled( root.FullName, includeArchive: true );
		var cache = new AssemblyDiskCache( Local );
		File.WriteAllText( Path.Combine( root.FullName, "Old.cs" ), "public class Old {}" );
		var local = await Build( cache );
		Assert.AreNotEqual( original.CacheKey, local.CacheKey );
		var shipped = await Build( cache, bundled: true );
		CollectionAssert.AreEqual( original.AssemblyData, shipped.AssemblyData );
		CollectionAssert.AreEqual( original.GetArchiveBytes(), shipped.GetArchiveBytes() );

		var razor = Path.Combine( root.FullName, "Old.razor" );
		File.WriteAllText( razor, "<div />" );
		Assert.AreEqual( original.Version, (await Build( cache, bundled: true )).Version );
		File.Delete( razor );

		File.WriteAllText( Path.Combine( root.FullName, "Game.cs" ), "public class Edited {}" );
		var edited = await Build( cache, bundled: true );
		Assert.AreNotEqual( original.Version, edited.Version );
		Assert.IsTrue( edited.Archive.SyntaxTrees.Any( t => t.FilePath == "Old.cs" ) );

		// A repeat launch only needs the shipped checksum, even if the archive is unavailable.
		File.Delete( Archive );
		Assert.AreEqual( edited.Version, (await Build( cache, bundled: true )).Version );

		// Steam now ships the edited class, so Old.cs becomes a leftover again.
		File.Delete( Path.Combine( root.FullName, "Old.cs" ) );
		var updated = await Build( null );
		updated.WritePrecompiled( root.FullName, includeArchive: true );
		File.WriteAllText( Path.Combine( root.FullName, "Old.cs" ), "public class Old {}" );
		Assert.AreEqual( updated.Version, (await Build( cache, bundled: true )).Version );
	}

	/// <summary>
	/// A failed initial Sandbox compile gets the shipped DLL and its own archive, without caching the failure.
	/// </summary>
	[TestMethod]
	public async Task SandboxFallback()
	{
		var original = await Build( null );
		original.WritePrecompiled( root.FullName, includeArchive: true );
		var cache = new AssemblyDiskCache( Local );
		File.WriteAllText( Path.Combine( root.FullName, "Game.cs" ), "invalid source" );
		await Build( cache, valid: false );
		var recovered = await Build( cache, bundled: true );
		CollectionAssert.AreEqual( original.AssemblyData, recovered.AssemblyData );
		CollectionAssert.AreEqual( original.GetArchiveBytes(), recovered.GetArchiveBytes() );
		Assert.AreEqual( original.CacheKey, recovered.CacheKey );
		Assert.IsFalse( Directory.Exists( Local ) );

		using var group = new CompileGroup( "Edited game" );
		var compiler = group.CreateCompiler( "test", root.FullName, new() );
		compiler.DiskCache = cache;
		compiler.UseAbsoluteSourcePaths = false;
		compiler.PrecompiledAssemblyPath = Dll;
		compiler.AllowPrecompiledFallback = true;
		File.WriteAllText( Path.Combine( root.FullName, "Game.cs" ), "public class Edited {}" );
		Assert.IsTrue( await group.BuildAsync() );
		Assert.AreNotEqual( original.Version, compiler.Output.Version );
		var editedArchive = compiler.Output.GetArchiveBytes();

		File.WriteAllText( Path.Combine( root.FullName, "Game.cs" ), "invalid source" );
		compiler.MarkForRecompile();
		Assert.IsFalse( await group.BuildAsync(), "Hotload must report errors instead of reverting edits." );

		using var received = new CompileGroup( "Received game" );
		var remote = received.CreateCompiler( "test", null, new() );
		remote.DiskCache = cache;
		remote.PrecompiledAssemblyPath = Dll;
		remote.AllowPrecompiledFallback = true;
		remote.UpdateFromArchive( compiler.Output.Archive, compiler.Output.GetArchiveBytes() );
		Assert.IsFalse( await received.BuildAsync(), "A server archive cannot select the installed fallback." );

		File.Delete( Archive );
		await Build( cache, valid: false, bundled: true );
		File.WriteAllBytes( Archive, editedArchive );
		await Build( cache, valid: false, bundled: true );
		File.WriteAllBytes( Archive, original.GetArchiveBytes() );
		File.AppendAllText( Dll, "corrupt" );
		await Build( cache, valid: false, bundled: true );
	}

	async Task<CompilerOutput> Build( AssemblyDiskCache cache, bool valid = true, bool absolutePaths = false, bool bundled = false )
	{
		using var group = new CompileGroup( "Disk cache" );
		var compiler = group.CreateCompiler( "test", root.FullName, new() );
		compiler.UseAbsoluteSourcePaths = absolutePaths;
		compiler.DiskCache = cache;
		compiler.PrepareCacheKey = cache is null && !bundled;
		if ( bundled )
		{
			compiler.PrecompiledAssemblyPath = Dll;
			compiler.AllowPrecompiledFallback = true;
		}
		Assert.AreEqual( valid, await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
		return compiler.Output;
	}

	/// <summary>
	/// Runtime builds can serve the same source to a client and rebuild after an edit without retaining Roslyn.
	/// </summary>
	[TestMethod]
	public async Task RuntimeRebuildAndReceive()
	{
		var path = Path.Combine( root.FullName, "Game.cs" );
		File.WriteAllText( path, "#warning example {0}\npublic class Game {}" );
		using var group = new CompileGroup( "Runtime" ) { IsRuntime = true };
		var compiler = group.CreateCompiler( "test", root.FullName, new() );
		compiler.UseAbsoluteSourcePaths = false;
		compiler.DiskCache = new AssemblyDiskCache( Local );
		Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
		AssertRuntimeOutput( compiler );

		var bytes = compiler.Output.GetArchiveBytes();
		using var client = new CompileGroup( "Client" ) { IsRuntime = true };
		var receiver = client.CreateCompiler( "test", null, new() );
		receiver.UpdateFromArchive( new CodeArchive( bytes ), bytes );
		Assert.IsTrue( await client.BuildAsync(), client.BuildResult.BuildDiagnosticsString() );
		AssertRuntimeOutput( receiver );
		CollectionAssert.AreEqual( bytes, receiver.Output.Archive.Serialize() );

		File.WriteAllText( path, "public class Game : Missing {}" );
		compiler.MarkForRecompile();
		Assert.IsFalse( await group.BuildAsync() );
		var error = group.BuildResult.Diagnostics.First( d => d.GetMessage().Contains( "Missing" ) );
		Assert.IsNull( error.Location.SourceTree );
		Assert.AreEqual( "Game.cs", error.Location.GetLineSpan().Path );
		Assert.IsNull( compiler.BuildResult );

		File.WriteAllText( path, "public class Edited {}" );
		compiler.MarkForRecompile();
		Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
		Assert.IsFalse( compiler.incrementalState.HasState );
		Assert.IsTrue( compiler.Output.Archive.Sources.Any( f => f.Text.Contains( "class Edited" ) ) );

		static void AssertRuntimeOutput( Compiler compiler )
		{
			Assert.IsFalse( compiler.incrementalState.HasState );
			Assert.IsNull( compiler.BuildResult );
			Assert.IsNotNull( compiler.MetadataReference );
			Assert.IsTrue( compiler.Output.Archive.Sources.All( f => f.Tree is null ) );
			var warning = compiler.Output.Diagnostics.First( d => d.Id == "CS1030" );
			Assert.IsTrue( warning.GetMessage().Contains( "example {0}" ) );
			Assert.IsNull( warning.Location.SourceTree );
			Assert.AreEqual( "Game.cs", warning.Location.GetLineSpan().Path );
			Assert.AreEqual( 0, warning.Location.GetLineSpan().StartLinePosition.Line );
		}
	}

	/// <summary>
	/// A clean launch hits the local entry. Truncation falls back, and edits compile under another key.
	/// </summary>
	[TestMethod]
	public async Task LocalHitEditCorruptionAndRevert()
	{
		var cache = new AssemblyDiskCache( Local );
		var original = await Build( cache );
		Assert.AreEqual( original.Version, (await Build( cache )).Version );
		Assert.IsFalse( File.Exists( Dll ) );

		var bad = Directory.GetFiles( Local, "*.cache" ).Single();
		File.WriteAllBytes( bad, [0] );
		var repaired = await Build( cache );
		Assert.AreNotEqual( original.Version, repaired.Version );
		CollectionAssert.AreEqual( repaired.AssemblyData, cache.Load( repaired.CacheKey ) );
		Assert.AreEqual( repaired.Version, (await Build( cache )).Version );

		original.WritePrecompiled( root.FullName, includeArchive: true );
		Assert.AreEqual( original.Version, (await Build( cache, bundled: true )).Version, "Shipped entry should win" );
		Assert.AreEqual( original.Version, (await Build( null, bundled: true )).Version );
		Assert.AreEqual( repaired.Version, (await Build( new AssemblyDiskCache( Local ) )).Version );
		var path = Path.Combine( root.FullName, "Game.cs" );
		File.AppendAllText( path, "\n// changed" );
		var changed = await Build( cache );
		Assert.AreNotEqual( original.CacheKey, changed.CacheKey );
		Assert.AreEqual( changed.Version, (await Build( cache )).Version );
		File.WriteAllText( path, "public class Game {}" );
		Assert.AreEqual( original.Version, (await Build( cache, bundled: true )).Version );
	}

	/// <summary>
	/// Local source with absolute paths gets its own entry, never the portable one.
	/// </summary>
	[TestMethod]
	public async Task AbsolutePathBuildsKeyedBySourcePaths()
	{
		var cache = new AssemblyDiskCache( Local );
		var portable = await Build( cache );
		portable.WritePrecompiled( root.FullName );

		var absolute = await Build( cache, absolutePaths: true, bundled: true );
		Assert.IsNotNull( absolute.CacheKey );
		Assert.AreNotEqual( portable.CacheKey, absolute.CacheKey );
		Assert.AreNotEqual( portable.Version, absolute.Version );
		Assert.AreEqual( absolute.Version, (await Build( cache, absolutePaths: true, bundled: true )).Version );
		Assert.AreEqual( 2, Directory.GetFiles( Local, "*.cache" ).Length );
	}

	/// <summary>
	/// Reject missing or malformed checksums and reject a valid DLL and checksum copied under a different input key.
	/// </summary>
	[TestMethod]
	public async Task ChecksumMatchesBothInputsAndDll()
	{
		var cache = new AssemblyDiskCache( Local );
		var first = await Build( cache );
		var file = Path.Combine( Local, $"{first.CacheKey}.cache" );
		File.WriteAllBytes( file, [0] );
		Assert.IsNull( cache.Load( first.CacheKey ) );
		cache.Store( first );
		File.AppendAllText( Path.Combine( root.FullName, "Game.cs" ), "\n// change" );
		var second = await Build( cache );
		File.Copy( file, Path.Combine( Local, $"{second.CacheKey}.cache" ), true );
		Assert.IsNull( cache.Load( second.CacheKey ) );
	}

	/// <summary>
	/// Cache IO failures leave a valid compile usable. Compiler errors don't publish anything.
	/// </summary>
	[TestMethod]
	public async Task WriteFailuresAndCompilerErrors()
	{
		File.WriteAllText( Local, "not a directory" );
		var cache = new AssemblyDiskCache( Local );
		Assert.IsTrue( (await Build( cache )).Successful );
		File.Delete( Local );
		File.AppendAllText( Path.Combine( root.FullName, "Game.cs" ), "invalid source!" );
		await Build( cache, valid: false );
		Assert.IsFalse( Directory.Exists( Local ) );
	}

	/// <summary>
	/// Readers see complete DLLs when two processes try to fill the same entry.
	/// </summary>
	[TestMethod]
	public async Task ConcurrentWritersPublishCompleteFiles()
	{
		var cache = new AssemblyDiskCache( Local );
		var output = await Build( cache );
		await Task.WhenAll( Enumerable.Range( 0, 6 ).Select( _ => Task.Run( () => cache.Store( output ) ) ) );
		CollectionAssert.AreEqual( output.AssemblyData, cache.Load( output.CacheKey ) );
		Assert.AreEqual( 1, Directory.GetFiles( Local ).Length );
	}

	/// <summary>
	/// Received archives are keyed by their original bytes and the receiving compiler's own policy.
	/// </summary>
	[TestMethod]
	public async Task ReceivedArchiveUsesItsOwnInputs()
	{
		var cache = new AssemblyDiskCache( Local );
		var project = await Build( cache );
		var original = project.GetArchiveBytes();

		async Task<CompilerOutput> Receive( byte[] bytes, bool whitelist = true )
		{
			using var group = new CompileGroup( "Received" );
			var archive = new CodeArchive( bytes );
			var compiler = group.CreateCompiler( archive.CompilerName, null, new() { Whitelist = whitelist } );
			compiler.DiskCache = cache;
			compiler.UpdateFromArchive( archive, bytes );
			Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
			return compiler.Output;
		}

		var received = await Receive( original );
		Assert.AreNotEqual( project.CacheKey, received.CacheKey );
		Assert.AreEqual( received.Version, (await Receive( original )).Version );
		Assert.AreNotEqual( received.CacheKey, (await Receive( original, whitelist: false )).CacheKey );

		var other = original.ToArray();
		other[9] = 3; // A different gzip OS field decompresses to exactly the same archive.
		Assert.AreNotEqual( received.CacheKey, (await Receive( other )).CacheKey );
	}

	/// <summary>
	/// Reading an older entry keeps it ahead of an unused entry during cleanup.
	/// </summary>
	[TestMethod]
	public async Task RecentlyReadEntrySurvivesCleanup()
	{
		var cache = new AssemblyDiskCache( Local );
		var first = await Build( cache );
		var path = Path.Combine( root.FullName, "Game.cs" );
		File.AppendAllText( path, "\n// second" );
		var second = await Build( cache );
		var firstFile = Path.Combine( Local, $"{first.CacheKey}.cache" );
		var secondFile = Path.Combine( Local, $"{second.CacheKey}.cache" );
		File.SetLastWriteTimeUtc( firstFile, DateTime.UtcNow.AddDays( -3 ) );
		File.SetLastWriteTimeUtc( secondFile, DateTime.UtcNow.AddDays( -2 ) );
		CollectionAssert.AreEqual( first.AssemblyData, cache.Load( first.CacheKey ) );

		File.AppendAllText( path, "\n// third" );
		var third = await Build( cache );
		new AssemblyDiskCache( Local, first.AssemblyData.Length + third.AssemblyData.Length + 64 ).Store( third );
		Assert.IsTrue( File.Exists( firstFile ) );
		Assert.IsFalse( File.Exists( secondFile ) );
	}

	/// <summary>
	/// Filling the bounded cache leaves unrelated files and the newest entry alone.
	/// </summary>
	[TestMethod]
	public async Task PrunesOldOwnedEntries()
	{
		var first = await Build( new AssemblyDiskCache( Local ) );
		var old = Directory.GetFiles( Local, "*.cache" ).Single();
		File.SetLastWriteTimeUtc( old, DateTime.UtcNow.AddDays( -2 ) );
		var unrelated = Path.Combine( Local, "other.cache" );
		File.WriteAllBytes( unrelated, [1] );
		var legacy = Path.Combine( Local, $"sandbox.{Guid.NewGuid():N}" );
		File.WriteAllBytes( legacy + ".dll", [1] );
		File.WriteAllBytes( legacy + ".sha256", [1] );
		File.WriteAllBytes( legacy + ".pdb", [1] );
		File.AppendAllText( Path.Combine( root.FullName, "Game.cs" ), "\n// edit" );
		var cache = new AssemblyDiskCache( Local, first.AssemblyData.LongLength + 512 );
		var second = await Build( cache );
		Assert.IsFalse( File.Exists( old ) );
		Assert.IsTrue( File.Exists( unrelated ) );
		Assert.IsFalse( File.Exists( legacy + ".dll" ) );
		Assert.IsFalse( File.Exists( legacy + ".sha256" ) );
		Assert.IsTrue( File.Exists( legacy + ".pdb" ) );
		CollectionAssert.AreEqual( second.AssemblyData, cache.Load( second.CacheKey ) );
	}
}
