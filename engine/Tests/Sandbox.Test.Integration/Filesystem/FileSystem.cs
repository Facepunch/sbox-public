using System;
using System.Linq;
using Sandbox.Diagnostics;

namespace FilesystemTests;

[TestClass]
public partial class FileSystemTest
{
	[TestInitialize]
	public void TestInitialize()
	{
		Logging.Enabled = true;

		if ( System.IO.Directory.Exists( ".source2/TestFolder" ) )
			System.IO.Directory.Delete( ".source2/TestFolder", true );

		System.IO.Directory.CreateDirectory( ".source2/TestFolder" );

		Sandbox.EngineFileSystem.Shutdown();
		Sandbox.EngineFileSystem.Initialize( ".source2/TestFolder", true );

		Sandbox.EngineFileSystem.Root.WriteAllText( "root_text_file.txt", "Hello" );

		Sandbox.EngineFileSystem.Root.CreateDirectory( "Addons/Red" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Red/red.txt", "Red" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Red/common.txt", "Red" );

		Sandbox.EngineFileSystem.Root.CreateDirectory( "Addons/Green" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Green/green.txt", "Green" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Green/common.txt", "Green" );

		Sandbox.EngineFileSystem.Root.CreateDirectory( "Addons/Blue" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Blue/blue.txt", "Blue" );
		Sandbox.EngineFileSystem.Root.WriteAllText( "Addons/Blue/common.txt", "Blue" );
	}

	/// <summary>A redirected file's folders exist while any file is under them, whatever their case, and no prefix of a name does.</summary>
	[TestMethod]
	public void RedirectedFoldersExistWhileTheyHoldFiles()
	{
		using var redirects = Sandbox.Internal.RedirectFileSystem.Create( "" );
		var target = Sandbox.EngineFileSystem.Root.GetFullPath( "root_text_file.txt" );
		bool Exists( string path ) => ((Zio.IFileSystem)redirects).DirectoryExists( path );

		Assert.IsFalse( Exists( "/" ) );
		redirects.AddAbsFile( "redirect_test/a/one.shader_c", target );
		redirects.AddAbsFile( "redirect_test/a/one.shader_c", target );
		redirects.Repoint( "redirect_test/a/one.shader_c", target );
		redirects.AddAbsFile( "redirect_test/b/two.txt", target );

		foreach ( var folder in new[] { "/", "/redirect_test", "/redirect_test/a", "/Redirect_Test/B" } ) Assert.IsTrue( Exists( folder ), folder );
		foreach ( var none in new[] { "/redirect_test/a/one.shader_c", "/redirect_test/a/one.shader", "/redirect", "/redirect_test/c" } ) Assert.IsFalse( Exists( none ), none );

		redirects.RemoveRedirect( "redirect_test/a/one.shader_c" );
		redirects.RemoveRedirect( "redirect_test/a/one.shader_c" );
		Assert.IsFalse( Exists( "/redirect_test/a" ), "added twice, it's still one file" );
		Assert.IsTrue( Exists( "/redirect_test" ) );
		redirects.RemoveRedirect( "redirect_test/b/two.txt" );
		Assert.IsFalse( Exists( "/" ) );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Sandbox.EngineFileSystem.Shutdown();

		if ( System.IO.Directory.Exists( ".source2/TestFolder" ) )
			System.IO.Directory.Delete( ".source2/TestFolder", true );

		Sandbox.EngineFileSystem.Initialize( Environment.CurrentDirectory );
	}

	[TestMethod]
	public void FindDirectory()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindDirectory( "/", "*", false ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Contains( "Addons" ) );
		Assert.IsFalse( paths.Contains( "Addons/Blue" ) );
		Assert.IsFalse( paths.Contains( "Addons/Red" ) );
		Assert.IsFalse( paths.Contains( "Addons/Green" ) );
	}

	[TestMethod]
	public void FindDirectoryFolder()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindDirectory( "/Addons", "*", false ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Contains( "Blue" ) );
		Assert.IsTrue( paths.Contains( "Red" ) );
		Assert.IsTrue( paths.Contains( "Green" ) );
	}

	[TestMethod]
	public void FindDirectoryRecursive()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindDirectory( "/", "*", true ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Contains( "Addons/Green" ) );
		Assert.IsTrue( paths.Contains( "Addons" ) );
		Assert.IsTrue( paths.Contains( "Addons/Blue" ) );
		Assert.IsTrue( paths.Contains( "Addons/Red" ) );
	}

	[TestMethod]
	public void FindDirectoryRecursiveSearch()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindDirectory( "/", "Red", true ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsFalse( paths.Contains( "Addons/Green" ) );
		Assert.IsFalse( paths.Contains( "Addons" ) );
		Assert.IsFalse( paths.Contains( "Addons/Blue" ) );
		Assert.IsTrue( paths.Contains( "Addons/Red" ) );
	}

	[TestMethod]
	public void FindFile()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindFile( "/", "*", false ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Length == 1 );
		Assert.IsTrue( paths.Contains( "root_text_file.txt" ) );
	}

	[TestMethod]
	public void FindFileRecursive()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindFile( "/", "*", true ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Contains( "root_text_file.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Blue/blue.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Blue/common.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Green/common.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Green/green.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Red/common.txt" ) );
		Assert.IsTrue( paths.Contains( "Addons/Red/red.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Red" ) );
	}

	[TestMethod]
	public void FindFileRecursiveSearch()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindFile( "/", "red.tx*", true ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Contains( "Addons/Red/red.txt" ) );
		Assert.IsFalse( paths.Contains( "root_text_file.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Blue/blue.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Blue/common.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Green/common.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Green/green.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Red/common.txt" ) );
		Assert.IsFalse( paths.Contains( "Addons/Red" ) );
	}

	[TestMethod]
	public void FindFileRecursiveSearchFolder()
	{
		var paths = Sandbox.EngineFileSystem.Root.FindFile( "/Addons/", "red.tx*", true ).ToArray();

		foreach ( var path in paths )
		{
			Console.WriteLine( path );
		}

		Assert.IsTrue( paths.Length == 1 );
		Assert.IsTrue( paths.Contains( "Red/red.txt" ) );
	}

	[TestMethod]
	public void Exists()
	{
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.FileExists( "/root_text_file.txt" ) );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "/Addons" ) );

		Assert.IsFalse( Sandbox.EngineFileSystem.Root.FileExists( "/missing_text_file.txt" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "/Windows" ) );

		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "/mnt/c/Windows" ) );
		Assert.ThrowsException<NotSupportedException>( () => Sandbox.EngineFileSystem.Root.DirectoryExists( "c:/Windows" ) );
		Assert.ThrowsException<ArgumentException>( () => Sandbox.EngineFileSystem.Root.DirectoryExists( "/.." ) );
	}

	[TestMethod]
	public void MountedFolders()
	{
		var fs = new Sandbox.AggregateFileSystem();

		var blue = fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "Addons/Blue" );
		var red = fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "Addons/Red" );
		var green = fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "Addons/Green" );

		Assert.IsTrue( fs.FileExists( "red.txt" ) );
		Assert.IsTrue( fs.FileExists( "green.txt" ) );
		Assert.IsTrue( fs.FileExists( "blue.txt" ) );

		Assert.AreEqual( fs.ReadAllText( "red.txt" ), "Red" );
		Assert.AreEqual( fs.ReadAllText( "green.txt" ), "Green" );
		Assert.AreEqual( fs.ReadAllText( "blue.txt" ), "Blue" );

		Assert.IsTrue( fs.FileExists( "common.txt" ) );
		Assert.AreEqual( fs.ReadAllText( "common.txt" ), "Green" );
	}

	[TestMethod]
	public void CreateDeleteDirectories()
	{
		Sandbox.EngineFileSystem.Root.CreateDirectory( "NewFolder" );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "NewFolder" ) );

		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E/F" ) );
		Sandbox.EngineFileSystem.Root.CreateDirectory( "A/B/C/D/E/F" );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A" ) );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C" ) );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E" ) );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E/F" ) );

		Sandbox.EngineFileSystem.Root.CreateDirectory( "NewFolder" );

		Sandbox.EngineFileSystem.Root.DeleteDirectory( "NewFolder" );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "NewFolder" ) );

		Sandbox.EngineFileSystem.Root.DeleteDirectory( "A/B/C", true );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A" ) );
		Assert.IsTrue( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E" ) );
		Assert.IsFalse( Sandbox.EngineFileSystem.Root.DirectoryExists( "A/B/C/D/E/F" ) );
	}

	[TestMethod]
	public void Temporary()
	{
		var files = Sandbox.EngineFileSystem.Temporary.FindFile( "/", "*", true ).ToArray();
		Assert.AreEqual( 0, files.Length );

		var str = "Hello this is some\ntext in a file";
		Sandbox.EngineFileSystem.Temporary.WriteAllText( "textfile.txt", str );

		Assert.AreEqual( str, Sandbox.EngineFileSystem.Temporary.ReadAllText( "textfile.txt" ) );

		files = Sandbox.EngineFileSystem.Temporary.FindFile( "/", "*", true ).ToArray();
		Assert.AreEqual( 1, files.Length );

		using ( var stream = Sandbox.EngineFileSystem.Temporary.OpenWrite( "binary.bin" ) )
		using ( var writer = new System.IO.BinaryWriter( stream ) )
		{
			for ( int i = 0; i < 1024 * 64; i++ )
			{
				writer.Write( i );
			}
		}

		using ( var stream = Sandbox.EngineFileSystem.Temporary.OpenRead( "binary.bin" ) )
		using ( var reader = new System.IO.BinaryReader( stream ) )
		{
			for ( int i = 0; i < 1024 * 64; i++ )
			{
				Assert.AreEqual( i, reader.ReadInt32() );
			}
		}
	}

	[TestMethod]
	public void ReadAllBytes()
	{
		var data = Sandbox.EngineFileSystem.Root.ReadAllBytes( "Addons/Green/green.txt" );
		Assert.AreNotEqual( 0, data.Length );
	}

	[TestMethod]
	public void GetRelativePathCaseInsensitive()
	{
		// GetRelativePath lowercases the physical path before calling ConvertPathFromInternal.
		// SubFileSystem(isCaseSensitive:false) is required so the base prefix "/Addons/Red"
		// is stripped from the lowercased input "/addons/red/red.txt" without throwing.
		var sub = Sandbox.EngineFileSystem.Root.CreateSubSystem( "Addons/Red" );
		var fullPath = Sandbox.EngineFileSystem.Root.GetFullPath( "Addons/Red/red.txt" );

		var relative = sub.GetRelativePath( fullPath );

		Assert.AreEqual( "/red.txt", relative );
	}

	[TestMethod]
	public void SubFileSystemCaseInsensitivePath()
	{
		// SubFileSystem is created with isCaseSensitive=false so the subpath prefix is stripped
		// case-insensitively. Without this, on Linux the physical FS resolves to actual disk
		// casing (e.g. /Addons/Red/…) but the SubFileSystem base was /addons/red, causing
		// ConvertPathFromDelegate to fail with an ordinal compare.
		var sub = Sandbox.EngineFileSystem.Root.CreateSubSystem( "addons/red" );

		Assert.IsTrue( sub.FileExists( "red.txt" ) );
		Assert.IsTrue( sub.FileExists( "common.txt" ) );
		Assert.AreEqual( "Red", sub.ReadAllText( "red.txt" ) );
		Assert.AreEqual( 2, sub.FindFile( "/", "*", false ).Count() );
	}

	[TestMethod]
	public void MountedFoldersCaseInsensitivePaths()
	{
		var fs = new Sandbox.AggregateFileSystem();

		fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "addons/blue" );
		fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "addons/red" );
		fs.CreateAndMount( Sandbox.EngineFileSystem.Root, "addons/green" );

		Assert.IsTrue( fs.FileExists( "red.txt" ) );
		Assert.IsTrue( fs.FileExists( "green.txt" ) );
		Assert.IsTrue( fs.FileExists( "blue.txt" ) );

		Assert.AreEqual( "Red", fs.ReadAllText( "red.txt" ) );
		Assert.AreEqual( "Green", fs.ReadAllText( "green.txt" ) );
		Assert.AreEqual( "Blue", fs.ReadAllText( "blue.txt" ) );
		Assert.AreEqual( "Green", fs.ReadAllText( "common.txt" ) );
	}

	[TestMethod]
	public void PrefixedSearchPathFiltersLookups()
	{
		static bool GameFileExists( string path ) => NativeEngine.FullFileSystem.FileExists( path, "GAME" );

		var tempDir = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"sbox_prefix_{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( tempDir, "alpha", "thumbs" ) );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( tempDir, "beta", "thumbs" ) );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( tempDir, "other" ) );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( tempDir, "alpha", "thumbs_extra" ) );

		System.IO.File.WriteAllText( System.IO.Path.Combine( tempDir, "alpha", "thumbs", "a.hlsl" ), "// alpha" );
		System.IO.File.WriteAllText( System.IO.Path.Combine( tempDir, "beta", "thumbs", "b.hlsl" ), "// beta" );
		System.IO.File.WriteAllText( System.IO.Path.Combine( tempDir, "other", "c.hlsl" ), "// other" );
		System.IO.File.WriteAllText( System.IO.Path.Combine( tempDir, "alpha", "thumbs_extra", "d.hlsl" ), "// extra" );

		NativeEngine.EngineGlue.AddPrefixedSearchPath( tempDir, "GAME", true, "alpha/thumbs/" );
		NativeEngine.EngineGlue.AddPrefixedSearchPath( tempDir, "GAME", true, "beta\\thumbs" );
		try
		{
			// Both prefixes on the same search-path root must match (case-insensitively)
			Assert.IsTrue( GameFileExists( "alpha/thumbs/a.hlsl" ) );
			Assert.IsTrue( GameFileExists( "ALPHA/THUMBS/a.hlsl" ) );
			Assert.IsTrue( GameFileExists( "beta/thumbs/b.hlsl" ) );

			// Sibling folders and prefix-name collisions without a slash boundary must be skipped
			Assert.IsFalse( GameFileExists( "other/c.hlsl" ) );
			Assert.IsFalse( GameFileExists( "alpha/thumbs_extra/d.hlsl" ) );

			// Files added later under an existing prefix (e.g. runtime-generated mount thumbs) resolve immediately
			System.IO.File.WriteAllText( System.IO.Path.Combine( tempDir, "alpha", "thumbs", "late.hlsl" ), "// late" );
			Assert.IsTrue( GameFileExists( "alpha/thumbs/late.hlsl" ) );

			// An unrestricted AddSearchPath for the same root promotes it to unrestricted
			NativeEngine.EngineGlue.AddSearchPath( tempDir, "GAME", true );
			Assert.IsTrue( GameFileExists( "other/c.hlsl" ) );
			Assert.IsTrue( GameFileExists( "alpha/thumbs_extra/d.hlsl" ) );
		}
		finally
		{
			NativeEngine.EngineGlue.RemoveSearchPath( tempDir, "GAME" );
			System.IO.Directory.Delete( tempDir, true );
		}
	}
}
