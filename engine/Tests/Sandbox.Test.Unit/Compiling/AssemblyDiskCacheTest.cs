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
	string Shipped => Path.Combine( root.FullName, "shipped" );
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

	async Task<CompilerOutput> Build( AssemblyDiskCache cache, bool valid = true, bool absolutePaths = false )
	{
		using var group = new CompileGroup( "Disk cache" );
		var compiler = group.CreateCompiler( "test", root.FullName, new() );
		compiler.UseAbsoluteSourcePaths = absolutePaths;
		compiler.DiskCache = cache;
		Assert.AreEqual( valid, await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );
		return compiler.Output;
	}

	/// <summary>
	/// A clean launch hits the local entry. Truncation falls back, and edits compile under another key.
	/// </summary>
	[TestMethod]
	public async Task LocalHitEditCorruptionAndRevert()
	{
		var cache = new AssemblyDiskCache( Shipped, Local );
		var original = await Build( cache );
		Assert.AreEqual( original.Version, (await Build( cache )).Version );
		Assert.IsFalse( Directory.Exists( Shipped ) );

		var bad = Directory.GetFiles( Local, "*.dll" ).Single();
		File.WriteAllBytes( bad, [0] );
		var repaired = await Build( cache );
		Assert.AreNotEqual( original.Version, repaired.Version );
		CollectionAssert.AreEqual( repaired.AssemblyData, File.ReadAllBytes( bad ) );
		Assert.AreEqual( repaired.Version, (await Build( cache )).Version );

		AssemblyDiskCache.Write( Shipped, original.CacheKey, original.AssemblyData );
		Assert.AreEqual( original.Version, (await Build( cache )).Version, "Shipped entry should win" );
		Assert.AreEqual( original.Version, (await Build( new AssemblyDiskCache( Shipped, null ) )).Version );
		Assert.AreEqual( repaired.Version, (await Build( new AssemblyDiskCache( null, Local ) )).Version );
		var path = Path.Combine( root.FullName, "Game.cs" );
		File.AppendAllText( path, "\n// changed" );
		var changed = await Build( cache );
		Assert.AreNotEqual( original.CacheKey, changed.CacheKey );
		Assert.AreEqual( changed.Version, (await Build( cache )).Version );
		File.WriteAllText( path, "public class Game {}" );
		Assert.AreEqual( original.Version, (await Build( cache )).Version );
	}

	/// <summary>
	/// Local source with absolute paths gets its own entry, never the portable one.
	/// </summary>
	[TestMethod]
	public async Task AbsolutePathBuildsKeyedBySourcePaths()
	{
		var cache = new AssemblyDiskCache( Shipped, Local );
		var portable = await Build( cache );
		AssemblyDiskCache.Write( Shipped, portable.CacheKey, portable.AssemblyData );

		var absolute = await Build( cache, absolutePaths: true );
		Assert.IsNotNull( absolute.CacheKey );
		Assert.AreNotEqual( portable.CacheKey, absolute.CacheKey );
		Assert.AreNotEqual( portable.Version, absolute.Version );
		Assert.AreEqual( absolute.Version, (await Build( cache, absolutePaths: true )).Version );
		Assert.AreEqual( 2, Directory.GetFiles( Local, "*.dll" ).Length );
	}

	/// <summary>
	/// Reject missing or malformed checksums and reject a valid DLL and checksum copied under a different input key.
	/// </summary>
	[TestMethod]
	public async Task ChecksumMatchesBothInputsAndDll()
	{
		var cache = new AssemblyDiskCache( Shipped, Local );
		var first = await Build( cache );
		var checksum = Path.Combine( Local, $"{first.CacheKey}.sha256" );
		File.Delete( checksum );
		Assert.IsNull( cache.LoadLocal( first ) );
		File.WriteAllBytes( checksum, [0] );
		Assert.IsNull( cache.LoadLocal( first ) );
		cache.Store( first );
		File.AppendAllText( Path.Combine( root.FullName, "Game.cs" ), "\n// change" );
		var second = await Build( cache );
		foreach ( var extension in new[] { "dll", "sha256" } )
		{
			File.Copy( Path.Combine( Local, $"{first.CacheKey}.{extension}" ), Path.Combine( Local, $"{second.CacheKey}.{extension}" ), true );
		}
		Assert.IsNull( cache.LoadLocal( second ) );
	}

	/// <summary>
	/// Cache IO failures leave a valid compile usable. Compiler errors don't publish anything.
	/// </summary>
	[TestMethod]
	public async Task WriteFailuresAndCompilerErrors()
	{
		File.WriteAllText( Local, "not a directory" );
		var cache = new AssemblyDiskCache( Shipped, Local );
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
		var cache = new AssemblyDiskCache( Shipped, Local );
		var output = await Build( cache );
		await Task.WhenAll( Enumerable.Range( 0, 6 ).Select( _ => Task.Run( () => cache.Store( output ) ) ) );
		CollectionAssert.AreEqual( output.AssemblyData, cache.LoadLocal( output ) );
		Assert.AreEqual( 2, Directory.GetFiles( Local ).Length );
	}

	/// <summary>
	/// Received archives are keyed by their original bytes and the receiving compiler's own policy.
	/// </summary>
	[TestMethod]
	public async Task ReceivedArchiveUsesItsOwnInputs()
	{
		var cache = new AssemblyDiskCache( Shipped, Local );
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
		var cache = new AssemblyDiskCache( Shipped, Local );
		var first = await Build( cache );
		var path = Path.Combine( root.FullName, "Game.cs" );
		File.AppendAllText( path, "\n// second" );
		var second = await Build( cache );
		var firstFile = Path.Combine( Local, $"{first.CacheKey}.dll" );
		var secondFile = Path.Combine( Local, $"{second.CacheKey}.dll" );
		File.SetLastWriteTimeUtc( firstFile, DateTime.UtcNow.AddDays( -3 ) );
		File.SetLastWriteTimeUtc( secondFile, DateTime.UtcNow.AddDays( -2 ) );
		CollectionAssert.AreEqual( first.AssemblyData, cache.LoadLocal( first ) );

		File.AppendAllText( path, "\n// third" );
		var third = await Build( cache );
		new AssemblyDiskCache( Shipped, Local, first.AssemblyData.Length + third.AssemblyData.Length + 64 ).Store( third );
		Assert.IsTrue( File.Exists( firstFile ) );
		Assert.IsFalse( File.Exists( secondFile ) );
	}

	/// <summary>
	/// Filling the bounded cache leaves unrelated files and the newest entry alone.
	/// </summary>
	[TestMethod]
	public async Task PrunesOldOwnedEntries()
	{
		var first = await Build( new AssemblyDiskCache( Shipped, Local ) );
		var old = Directory.GetFiles( Local, "*.dll" ).Single();
		File.SetLastWriteTimeUtc( old, DateTime.UtcNow.AddDays( -2 ) );
		var unrelated = Path.Combine( Local, "other.dll" );
		File.WriteAllBytes( unrelated, [1] );
		File.AppendAllText( Path.Combine( root.FullName, "Game.cs" ), "\n// edit" );
		var cache = new AssemblyDiskCache( Shipped, Local, first.AssemblyData.LongLength + 512 );
		var second = await Build( cache );
		Assert.IsFalse( File.Exists( old ) );
		Assert.IsTrue( File.Exists( unrelated ) );
		CollectionAssert.AreEqual( second.AssemblyData, cache.LoadLocal( second ) );
	}
}
