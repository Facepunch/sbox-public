using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;

namespace BorealisTests;

/// <summary>
/// A package's shader sources, which the download cache keeps named by their hash, laid out by name for Borealis.Vulkan
/// (<see cref="BorealisVulkanRenderBackend.LayOut"/>): once per folder however many ask at once, a vfx compile left out by its
/// name whatever its file on disk is called, a source rewritten in place laid out again, and a mount going while it's laid out
/// not kept, so the next ask lays it out.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GameSourcesLayoutTests
{
	/// <summary>A mount whose files are elsewhere on disk under other names (as the download cache's), counting its listings.</summary>
	sealed class HashedFiles : Zio.FileSystems.PhysicalFileSystem
	{
		// The mount's files, under Root: the mount's view starts there
		public static readonly Zio.UPath Root = "/package";
		public readonly Dictionary<Zio.UPath, string> Files = new();
		public int Listings;
		public Action Listing;

		protected override IEnumerable<Zio.UPath> EnumeratePathsImpl( Zio.UPath path, string searchPattern, SearchOption searchOption, Zio.SearchTarget searchTarget )
		{
			Interlocked.Increment( ref Listings );
			Listing?.Invoke();
			var under = path.FullName.TrimEnd( '/' ) + "/";
			lock ( Files ) return Files.Keys.Where( k => k.FullName.StartsWith( under, StringComparison.OrdinalIgnoreCase ) ).ToList();
		}

		protected override bool DirectoryExistsImpl( Zio.UPath path ) => path == Root || base.DirectoryExistsImpl( path );

		protected override bool FileExistsImpl( Zio.UPath path )
		{
			lock ( Files ) return Files.ContainsKey( path );
		}

		protected override string ConvertPathToInternalImpl( Zio.UPath path )
		{
			lock ( Files ) return Files.TryGetValue( path, out var full ) ? full : base.ConvertPathToInternalImpl( path );
		}
	}

	static readonly byte[] VfxCompile = [0x10, 0, 0, 0, 0x0c, 0, 0x01, 0];
	static readonly byte[] SlangCompile = "SLGC\u0001\0\0\0"u8.ToArray();

	DirectoryInfo temp;
	string store;
	HashedFiles files;
	Zio.FileSystems.SubFileSystem under;
	BaseFileSystem mount;

	[TestInitialize]
	public void Start()
	{
		temp = Directory.CreateTempSubdirectory( "borealis-gamesources-" );
		store = temp.CreateSubdirectory( "download" ).FullName;
		EngineFileSystem.Initialize( temp.CreateSubdirectory( "root" ).FullName, skipBaseFolderInit: true );
		files = new HashedFiles();
		under = new Zio.FileSystems.SubFileSystem( files, HashedFiles.Root );
		mount = new BaseFileSystem( under );
		Put( "shaders/rock.shader", "rock-hash", "MODES { Default(); }" );
		Put( "shaders/rock.shader_c", "rock-compile-hash", VfxCompile );
		Put( "shaders/other.shader_c", "other-compile-hash", SlangCompile );
		Put( "shaders/common/lighting.slangh", "lighting-hash", "// lighting" );
	}

	[TestCleanup]
	public void Stop()
	{
		under.Dispose();
		EngineFileSystem.Shutdown();
		temp.Delete( recursive: true );
	}

	void Put( string name, string hash, string text ) => Put( name, hash, System.Text.Encoding.UTF8.GetBytes( text ) );

	void Put( string name, string hash, byte[] data )
	{
		var full = Path.Combine( store, hash );
		File.WriteAllBytes( full, data );
		lock ( files.Files ) files.Files[HashedFiles.Root / name] = full;
	}

	string LayOut( string path ) => BorealisVulkanRenderBackend.LayOut( mount, path, mount.GetFullPath( path ), out _ );

	[TestMethod]
	public void LegacyCompileDoesNotLayOutTheShaderFolder()
	{
		const string path = "shaders/rock.shader_c";
		var full = mount.GetFullPath( path );
		Assert.IsNull( BorealisVulkanRenderBackend.LayOut( mount, path, full, out var failed ) );
		Assert.IsFalse( failed );
		Assert.AreEqual( 0, files.Listings );

		File.WriteAllBytes( full, Array.Empty<byte>() );
		Assert.IsNull( BorealisVulkanRenderBackend.LayOut( mount, path, full, out failed ) );
		Assert.IsTrue( failed, "An incomplete header must be retried." );

		File.WriteAllBytes( full, SlangCompile );
		CollectionAssert.AreEqual( SlangCompile, File.ReadAllBytes( LayOut( path ) ) );
		Assert.AreEqual( 1, files.Listings );
	}

	/// <summary>
	/// Files on disk with no extension (named by their hash) are classed by the names the mount gives them: the vfx compile
	/// beside a source isn't laid out, a Slang compile and the headers are.
	/// </summary>
	[TestMethod]
	public void HashNamedFilesAreToldByTheirNames()
	{
		var rock = LayOut( "shaders/rock.shader" );
		Assert.IsNotNull( rock );
		Assert.AreEqual( "MODES { Default(); }", File.ReadAllText( rock ) );
		var folder = Path.GetDirectoryName( rock );
		Assert.IsFalse( File.Exists( Path.Combine( folder, "rock.shader_c" ) ), "a vfx compile isn't a module" );
		CollectionAssert.AreEqual( SlangCompile, File.ReadAllBytes( Path.Combine( folder, "other.shader_c" ) ), "a Slang compile is" );
		Assert.IsTrue( File.Exists( Path.Combine( folder, "common", "lighting.slangh" ) ) );
		Assert.AreEqual( 0, Directory.GetFiles( folder, "*.tmp", SearchOption.AllDirectories ).Length, "nothing half copied is left" );
	}

	/// <summary>Many asking for a folder at once lay it out once: one listing, one folder, the same file for all.</summary>
	[TestMethod]
	public void AFolderAskedForAtOnceIsLaidOutOnce()
	{
		files.Listing = () => Thread.Sleep( 100 );
		using var start = new Barrier( 8 );
		var tasks = Enumerable.Range( 0, 8 ).Select( _ => Task.Run( () =>
		{
			start.SignalAndWait();
			return LayOut( "shaders/rock.shader" );
		} ) ).ToArray();
		Assert.IsTrue( Task.WaitAll( tasks, TimeSpan.FromSeconds( 30 ) ) );
		Assert.AreEqual( 1, files.Listings, "listed once" );
		Assert.AreEqual( 1, tasks.Select( t => t.Result ).Distinct().Count() );
		Assert.IsNotNull( tasks[0].Result );

		// Asked again with nothing changed: not listed again
		Assert.AreEqual( tasks[0].Result, LayOut( "shaders/rock.shader" ) );
		Assert.AreEqual( 1, files.Listings );
	}

	/// <summary>A source rewritten in place (the same file on disk) is laid out again, beside the old layout, not over it.</summary>
	[TestMethod]
	public void ASourceRewrittenInPlaceIsLaidOutAgain()
	{
		var before = LayOut( "shaders/rock.shader" );
		Put( "shaders/rock.shader", "rock-hash", "MODES { Default(); Depth(); }" );
		File.SetLastWriteTimeUtc( Path.Combine( store, "rock-hash" ), DateTime.UtcNow.AddMinutes( 1 ) );
		var after = LayOut( "shaders/rock.shader" );
		Assert.AreNotEqual( before, after );
		Assert.AreEqual( "MODES { Default(); Depth(); }", File.ReadAllText( after ) );
		Assert.AreEqual( "MODES { Default(); }", File.ReadAllText( before ), "the old layout is left as it was" );
	}

	/// <summary>
	/// A header the shader imports rewritten, the shader itself untouched: told written, the next look of the shader lays its
	/// folder out again, with the new header beside it.
	/// </summary>
	[TestMethod]
	public void AnIncludeRewrittenIsLaidOutAgain()
	{
		var before = LayOut( "shaders/rock.shader" );
		Put( "shaders/common/lighting.slangh", "lighting-hash", "// lighting, rewritten" );
		File.SetLastWriteTimeUtc( Path.Combine( store, "lighting-hash" ), DateTime.UtcNow.AddMinutes( 1 ) );
		BorealisVulkanRenderBackend.SourceWritten( "/shaders/common/lighting.slangh" );
		var after = LayOut( "shaders/rock.shader" );
		Assert.AreNotEqual( before, after );
		Assert.AreEqual( "// lighting, rewritten", File.ReadAllText( Path.Combine( Path.GetDirectoryName( after ), "common", "lighting.slangh" ) ) );
	}

	/// <summary>
	/// An HLSL include rewritten: the write callback lays the folder out again before the shader library's generation moves,
	/// so a lookup that sees the new generation lays out the new include, not the old folder under the new generation.
	/// </summary>
	[TestMethod]
	public void AWrittenIncludeIsLaidOutBeforeTheLibrarySeesIt()
	{
		Put( "shaders/common/fog.hlsl", "fog-hash", "// fog" );
		var before = LayOut( "shaders/rock.shader" );
		Put( "shaders/common/fog.hlsl", "fog-hash", "// fog, rewritten" );
		File.SetLastWriteTimeUtc( Path.Combine( store, "fog-hash" ), DateTime.UtcNow.AddMinutes( 1 ) );
		string seen = null;
		BorealisVulkanRenderBackend.ShaderFileWritten( "/shaders/common/fog.hlsl", _ => seen = LayOut( "shaders/rock.shader" ) );
		Assert.IsNotNull( seen, "the library was told" );
		Assert.AreNotEqual( before, seen, "laid out again before the library's generation moved" );
		Assert.AreEqual( "// fog, rewritten", File.ReadAllText( Path.Combine( Path.GetDirectoryName( seen ), "common", "fog.hlsl" ) ) );
		Assert.IsTrue( Borealis.Shaders.ShaderLibrary.IsShaderSource( "/shaders/common/fog.hlsl" ) && Borealis.Shaders.ShaderLibrary.IsShaderSource( "a.FXC" ), "the library takes HLSL includes as shader sources too" );
	}

	/// <summary>
	/// A file going while its folder is listed (its package unmounting), or the listing failing, isn't kept as the folder's
	/// layout: that ask finds nothing, and the next lays the folder out.
	/// </summary>
	[TestMethod]
	public void AMountGoingWhileItsFolderIsLaidOutIsntKept()
	{
		var lighting = Path.Combine( store, "lighting-hash" );
		var saved = File.ReadAllBytes( lighting );
		files.Listing = () => File.Delete( lighting );
		Assert.IsNull( LayOut( "shaders/rock.shader" ), "a file gone while it's laid out" );

		files.Listing = () => throw new IOException( "unmounted" );
		Assert.IsNull( LayOut( "shaders/rock.shader" ), "the listing failing" );

		files.Listing = null;
		File.WriteAllBytes( lighting, saved );
		var rock = LayOut( "shaders/rock.shader" );
		Assert.IsNotNull( rock, "laid out once it's back" );
		Assert.IsTrue( File.Exists( Path.Combine( Path.GetDirectoryName( rock ), "common", "lighting.slangh" ) ) );
		Assert.AreEqual( 3, files.Listings );
	}
}
