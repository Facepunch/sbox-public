using System;
using System.IO;

namespace FilesystemTests;

[TestClass]
public class FileSystemTest
{
	/// <summary>
	/// A folder made with its parents is found in any case afterwards, even when the parent's listing was read just
	/// before the parents existed (on Linux, where the disk is case-sensitive and we look names up ignoring case).
	/// </summary>
	[TestMethod]
	public void FolderMadeWithItsParentsIsFoundIgnoringCase()
	{
		var dir = Directory.CreateTempSubdirectory( "sbox-fs-case" );
		try
		{
			var fs = new LocalFileSystem( dir.FullName );
			fs.WriteAllText( "root.txt", "root" );
			fs.CreateDirectory( "Addons/Red" );
			fs.WriteAllText( "Addons/Red/red.txt", "Red" );

			Assert.IsTrue( fs.DirectoryExists( "addons/red" ) );
			Assert.AreEqual( "Red", fs.ReadAllText( "addons/red/red.txt" ) );
			Assert.AreEqual( "Red", fs.CreateSubSystem( "addons/red" ).ReadAllText( "red.txt" ) );
			fs.Dispose();
		}
		finally
		{
			dir.Delete( true );
		}
	}

	/// <summary>
	/// Writing then reading a text file should round-trip the content,
	/// and existence checks should reflect the write.
	/// </summary>
	[TestMethod]
	public void WriteReadText()
	{
		var fs = new MemoryFileSystem();

		Assert.IsFalse( fs.FileExists( "hello.txt" ) );

		fs.WriteAllText( "hello.txt", "hello world" );

		Assert.IsTrue( fs.FileExists( "hello.txt" ) );
		Assert.AreEqual( "hello world", fs.ReadAllText( "hello.txt" ) );
	}

	private sealed class ContendedFileSystem : Zio.FileSystems.PhysicalFileSystem
	{
		internal Action OnOpenFailed { get; set; }
		internal int OpenAttempts { get; private set; }

		protected override Stream OpenFileImpl( Zio.UPath path, FileMode mode, FileAccess access, FileShare share )
		{
			OpenAttempts++;

			try
			{
				return base.OpenFileImpl( path, mode, access, share );
			}
			catch ( IOException )
			{
				OnOpenFailed?.Invoke();
				throw;
			}
		}
	}

	/// <summary>
	/// A writer can recover when a competing handle closes. A persistent lock leaves the existing file intact.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void WriteAllTextRetriesLockedFile( bool releaseAfterFirstOpen )
	{
		var path = Path.GetTempFileName();
		try
		{
			File.WriteAllText( path, "original" );
			using var backend = new ContendedFileSystem();
			var fs = new BaseFileSystem( backend );
			var file = backend.ConvertPathFromInternal( path ).FullName;

			using ( var handle = File.Open( path, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) )
			{
				if ( releaseAfterFirstOpen )
				{
					backend.OnOpenFailed = handle.Dispose;
					fs.WriteAllText( file, "updated" );
					Assert.AreEqual( 2, backend.OpenAttempts );
				}
				else
				{
					Assert.ThrowsException<IOException>( () => fs.WriteAllText( file, "updated" ) );
					Assert.AreEqual( 3, backend.OpenAttempts );
				}
			}

			Assert.AreEqual( releaseAfterFirstOpen ? "updated" : "original", File.ReadAllText( path ) );
		}
		finally
		{
			File.Delete( path );
		}
	}

	/// <summary>
	/// Binary content should round-trip byte for byte.
	/// </summary>
	[TestMethod]
	public void WriteReadBytes()
	{
		var fs = new MemoryFileSystem();
		var data = new byte[] { 0, 1, 2, 255, 128, 7 };

		fs.WriteAllBytes( "blob.bin", data );

		CollectionAssert.AreEqual( data, fs.ReadAllBytes( "blob.bin" ).ToArray() );
		Assert.AreEqual( data.Length, fs.FileSize( "blob.bin" ) );
	}

	/// <summary>
	/// Deleting a file should make it stop existing.
	/// </summary>
	[TestMethod]
	public void DeleteFile()
	{
		var fs = new MemoryFileSystem();
		fs.WriteAllText( "doomed.txt", "x" );

		fs.DeleteFile( "doomed.txt" );

		Assert.IsFalse( fs.FileExists( "doomed.txt" ) );
	}

	/// <summary>
	/// Directories should be creatable, discoverable and deletable.
	/// </summary>
	[TestMethod]
	public void Directories()
	{
		var fs = new MemoryFileSystem();

		Assert.IsFalse( fs.DirectoryExists( "sub" ) );

		fs.CreateDirectory( "sub" );
		Assert.IsTrue( fs.DirectoryExists( "sub" ) );

		fs.WriteAllText( "sub/file.txt", "content" );
		Assert.IsTrue( fs.FileExists( "sub/file.txt" ) );

		fs.DeleteDirectory( "sub", recursive: true );
		Assert.IsFalse( fs.DirectoryExists( "sub" ) );
	}

	/// <summary>
	/// FindFile should filter by pattern and respect the recursive flag.
	/// </summary>
	[TestMethod]
	public void FindFile()
	{
		var fs = new MemoryFileSystem();
		fs.WriteAllText( "a.txt", "" );
		fs.WriteAllText( "b.txt", "" );
		fs.WriteAllText( "c.json", "" );
		fs.CreateDirectory( "sub" );
		fs.WriteAllText( "sub/d.txt", "" );

		var txt = fs.FindFile( "/", "*.txt" ).ToList();
		Assert.AreEqual( 2, txt.Count );

		var all = fs.FindFile( "/", "*.txt", recursive: true ).ToList();
		Assert.AreEqual( 3, all.Count );
	}

	/// <summary>
	/// A folder given with "./" or a trailing slash still lists whole names relative to it, the same as the plain folder.
	/// </summary>
	[TestMethod]
	public void FindFileWithUnnormalizedFolderReturnsCompleteNames()
	{
		var fs = new MemoryFileSystem();
		fs.CreateDirectory( "code/sub" );
		fs.WriteAllText( "code/MyGame.cs", "" );
		fs.WriteAllText( "code/sub/Player.cs", "" );

		foreach ( var folder in new[] { "./code", "code/", "/./code/", "code/sub/.." } )
		{
			CollectionAssert.AreEquivalent( new[] { "MyGame.cs" }, fs.FindFile( folder ).ToArray(), folder );
			CollectionAssert.AreEquivalent( new[] { "MyGame.cs", "sub/Player.cs" }, fs.FindFile( folder, recursive: true ).ToArray(), folder );
			CollectionAssert.AreEquivalent( new[] { "sub" }, fs.FindDirectory( folder ).ToArray(), folder );
		}
	}

	/// <summary>
	/// A sub-system should scope all paths beneath its root.
	/// </summary>
	[TestMethod]
	public void SubSystemScopesPaths()
	{
		var fs = new MemoryFileSystem();
		fs.CreateDirectory( "scoped" );
		fs.WriteAllText( "scoped/inner.txt", "inner" );

		var sub = fs.CreateSubSystem( "scoped" );

		Assert.IsTrue( sub.FileExists( "inner.txt" ) );
		Assert.AreEqual( "inner", sub.ReadAllText( "inner.txt" ) );

		sub.WriteAllText( "written.txt", "from sub" );
		Assert.AreEqual( "from sub", fs.ReadAllText( "scoped/written.txt" ) );
	}

	/// <summary>
	/// WriteJson/ReadJson should round-trip an object, and ReadJson should
	/// return the default for a missing file.
	/// </summary>
	[TestMethod]
	public void JsonRoundTrip()
	{
		var fs = new MemoryFileSystem();

		fs.WriteJson( "data.json", new TestPayload { Name = "bob", Count = 3 } );

		var loaded = fs.ReadJson<TestPayload>( "data.json" );
		Assert.AreEqual( "bob", loaded.Name );
		Assert.AreEqual( 3, loaded.Count );

		var missing = fs.ReadJson<TestPayload>( "missing.json", new TestPayload { Name = "fallback" } );
		Assert.AreEqual( "fallback", missing.Name );
	}

	/// <summary>
	/// Stream based writes should be readable back through OpenRead.
	/// </summary>
	[TestMethod]
	public void StreamRoundTrip()
	{
		var fs = new MemoryFileSystem();

		using ( var w = fs.OpenWrite( "stream.bin" ) )
		{
			w.Write( new byte[] { 1, 2, 3 }, 0, 3 );
		}

		using var r = fs.OpenRead( "stream.bin" );
		var buffer = new byte[3];
		r.ReadExactly( buffer );

		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, buffer );
	}

	/// <summary>
	/// The content CRC should be stable for identical content and change
	/// when the content changes.
	/// </summary>
	[TestMethod]
	public void CrcTracksContent()
	{
		var fs = new MemoryFileSystem();
		fs.WriteAllText( "crc.txt", "version one" );

		var first = fs.GetCrc( "crc.txt" );
		Assert.AreEqual( first, fs.GetCrc( "crc.txt" ) );

		fs.WriteAllText( "crc.txt", "version two" );
		Assert.AreNotEqual( first, fs.GetCrc( "crc.txt" ) );
	}

	/// <summary>
	/// Paths lowercase the same on every machine. Turkish lowercases I to a dotless ı.
	/// </summary>
	[TestMethod]
	public void NormalizeFilenameIgnoresTheUsersCulture()
	{
		var previous = System.Globalization.CultureInfo.CurrentCulture;
		System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo( "tr-TR" );

		try
		{
			Assert.AreEqual( "ui/icons/item.png", BaseFileSystem.NormalizeFilename( "UI\\Icons/Item.png" ) );
		}
		finally
		{
			System.Globalization.CultureInfo.CurrentCulture = previous;
		}
	}

	/// <summary>
	/// An aggregate finds the disk path through whichever mounted filesystem has the file, and returns null
	/// when none does. Zio's aggregate is a read-only filesystem with no fallback, so treating it as a plain
	/// read-only wrapper throws, which broke every stylesheet @import.
	/// </summary>
	[TestMethod]
	public void GetFullPathOnAggregate()
	{
		var dir = Directory.CreateTempSubdirectory( "sbox-fs-fullpath" );
		var aggregate = new AggregateFileSystem();
		var local = new LocalFileSystem( dir.FullName );
		try
		{
			Assert.IsNull( aggregate.GetFullPath( "styles/_theme.scss" ) );

			local.CreateDirectory( "styles" );
			local.WriteAllText( "styles/_theme.scss", ".a {}" );
			aggregate.Mount( local );

			AssertSamePath( Path.Combine( dir.FullName, "styles", "_theme.scss" ), aggregate.GetFullPath( "styles/_theme.scss" ) );
			Assert.IsNull( aggregate.GetFullPath( "styles/missing.scss" ) );
		}
		finally
		{
			aggregate.Dispose();
			local.Dispose();
			dir.Delete( true );
		}
	}

	/// <summary>
	/// A read-only local filesystem, like a game install folder, and a sub filesystem both return the disk path.
	/// </summary>
	[TestMethod]
	public void GetFullPathOnReadOnlyAndSubFileSystems()
	{
		var dir = Directory.CreateTempSubdirectory( "sbox-fs-fullpath" );
		var readOnly = new LocalFileSystem( dir.FullName, makereadonly: true );
		var local = new LocalFileSystem( dir.FullName );
		try
		{
			var expected = Path.Combine( dir.FullName, "maps", "a.bsp" );
			local.CreateDirectory( "maps" );

			Assert.IsTrue( readOnly.IsReadOnly );
			AssertSamePath( expected, readOnly.GetFullPath( "maps/a.bsp" ) );
			AssertSamePath( expected, local.CreateSubSystem( "maps" ).GetFullPath( "a.bsp" ) );
		}
		finally
		{
			readOnly.Dispose();
			local.Dispose();
			dir.Delete( true );
		}
	}

	static void AssertSamePath( string expected, string actual )
	{
		Assert.IsNotNull( actual );
		Assert.AreEqual( Path.GetFullPath( expected ), Path.GetFullPath( actual ), ignoreCase: true );
	}

	class TestPayload
	{
		public string Name { get; set; }
		public int Count { get; set; }
	}
}
