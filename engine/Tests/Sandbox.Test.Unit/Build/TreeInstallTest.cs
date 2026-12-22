using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Facepunch.Steps;

namespace BuildTests;

/// <summary>
/// <see cref="TreeInstall"/>, pointed at a temporary folder: one restore at a time, and only a complete copy swapped in.
/// </summary>
[TestClass]
public class TreeInstallTest
{
	string root;

	[TestInitialize]
	public void Initialize() => root = Directory.CreateDirectory( Path.Combine( Path.GetTempPath(), $"treeinstall-{Guid.NewGuid():N}" ) ).FullName;

	[TestCleanup]
	public void Cleanup()
	{
		try { Directory.Delete( root, true ); }
		catch ( IOException ) { }
	}

	string MakeTree( string name, params (string Path, string Text)[] files )
	{
		var tree = Path.Combine( root, name );
		foreach ( var (path, text) in files )
		{
			var file = Path.Combine( tree, path );
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.WriteAllText( file, text );
		}
		return tree;
	}

	static Exception InUse( Exception error ) => new IOException( "in use", error );

	static string[] Files( string folder ) => Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories )
		.Select( f => Path.GetRelativePath( folder, f ).Replace( '\\', '/' ) ).Order().ToArray();

	[TestMethod]
	public void Install_ReplacesTheFolderWhole()
	{
		var release = MakeTree( "release", ("dotnet.exe", "new"), ("shared/fx/coreclr.dll", "new core") );
		var target = MakeTree( "bin/dotnet", ("dotnet.exe", "old"), ("shared/fx/gone.dll", "only in the old release") );

		var written = TreeInstall.Install( release, target, null, InUse, null );

		CollectionAssert.AreEqual( new[] { "dotnet.exe", "shared/fx/coreclr.dll" }, Files( target ) );
		Assert.AreEqual( "new core", File.ReadAllText( Path.Combine( target, "shared", "fx", "coreclr.dll" ) ) );
		CollectionAssert.AreEquivalent( Files( target ).Select( f => Path.GetFullPath( Path.Combine( target, f ) ) ).ToArray(), written.Select( Path.GetFullPath ).ToArray() );
		Assert.AreEqual( 0, Directory.GetDirectories( Path.Combine( root, "bin" ), ".dotnet-*" ).Length, "the install left its copies behind" );
	}

	// What another restore's cleanup did to a copy under way: a file the copy already had is gone
	[TestMethod]
	public void Install_NeverSwapsInAnIncompleteCopy()
	{
		var release = MakeTree( "release", ("dotnet.exe", "new"), ("shared/fx/coreclr.dll", "new core") );
		var target = MakeTree( "bin/dotnet", ("dotnet.exe", "old") );

		Assert.ThrowsException<InvalidDataException>( () => TreeInstall.Install( release, target,
			( staging, _ ) => File.Delete( Path.Combine( staging, "shared", "fx", "coreclr.dll" ) ), InUse, null ) );

		CollectionAssert.AreEqual( new[] { "dotnet.exe" }, Files( target ), "the release before was touched" );
		Assert.AreEqual( "old", File.ReadAllText( Path.Combine( target, "dotnet.exe" ) ) );
		Assert.AreEqual( 0, Directory.GetDirectories( Path.Combine( root, "bin" ), ".dotnet-*" ).Length, "the install left its copy behind" );
	}

	[TestMethod]
	public void Validate_RefusesAShortFile()
	{
		var release = MakeTree( "release", ("a.dll", "0123456789") );
		var copy = MakeTree( "copy", ("a.dll", "01234") );

		Assert.ThrowsException<InvalidDataException>( () => TreeInstall.Validate( release, copy ) );
		File.WriteAllText( Path.Combine( copy, "a.dll" ), "0123456789" );
		TreeInstall.Validate( release, copy );
	}

	// What the platform adds (ICU on Linux) goes in with the copy
	[TestMethod]
	public void Install_TakesWhatCompleteAdds()
	{
		var release = MakeTree( "release", ("dotnet", "new") );
		var target = Path.Combine( root, "bin", "dotnet" );

		var written = TreeInstall.Install( release, target, ( staging, staged ) =>
		{
			var extra = Path.Combine( staging, "libicu.so" );
			File.WriteAllText( extra, "icu" );
			staged.Add( extra );
		}, InUse, null );

		CollectionAssert.AreEqual( new[] { "dotnet", "libicu.so" }, Files( target ) );
		Assert.AreEqual( 2, written.Count );
	}

	[TestMethod]
	public void Lock_KeepsASecondRestoreWaitingUntilTheFirstLetsGo()
	{
		var path = Path.Combine( root, "bin", ".sbox-thirdparty.lock" );
		var first = TreeInstall.Lock( path, TimeSpan.FromSeconds( 1 ) );

		// A second holder times out while the first holds it
		Assert.ThrowsException<TimeoutException>( () => Task.Run( () => TreeInstall.Lock( path, TimeSpan.FromMilliseconds( 300 ) ) ).GetAwaiter().GetResult() );

		// And gets it once the first lets go, having been told it waits: the first lets go only after it's told
		var waited = 0;
		using var waiting = new ManualResetEventSlim();
		var second = Task.Run( () => TreeInstall.Lock( path, TimeSpan.FromSeconds( 30 ), () =>
		{
			Interlocked.Increment( ref waited );
			waiting.Set();
		} ) );
		Assert.IsTrue( waiting.Wait( TimeSpan.FromSeconds( 30 ) ), "the second was never told it waits" );
		Assert.IsFalse( second.IsCompleted, "the second got the lock while the first held it" );
		first.Dispose();

		using var held = second.GetAwaiter().GetResult();
		Assert.AreEqual( 1, waited );
	}

	// The file staying on disk is no lock: only a process holding it open is
	[TestMethod]
	public void Lock_LeftOnDiskBlocksNothing()
	{
		var path = Path.Combine( root, "bin", ".sbox-thirdparty.lock" );
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		File.WriteAllText( path, "left by a process that died" );

		using var held = TreeInstall.Lock( path, TimeSpan.Zero );
		Assert.IsNotNull( held );
	}
}
