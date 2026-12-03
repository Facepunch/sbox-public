using System;
using System.IO;
using Borealis.Source2;

namespace BorealisTests;

/// <summary>
/// Where Borealis finds a compiled file, as the engine's search path does: its own folders first, then for a resource its
/// other folders (the content addon, the menu's files) before a game's mounts, which can't replace a file the engine ships;
/// a shader a game ships still shadows one of the same name in those folders.
/// </summary>
[TestClass]
public class ContentFilesOrderTests
{
	string folder;

	[TestInitialize]
	public void Make()
	{
		folder = Path.Combine( Path.GetTempPath(), $"borealis-content-order-{Guid.NewGuid():N}" );
		foreach ( var dir in (string[])["core/materials", "transients/materials", "transients/shaders", "mounted/materials", "mounted/shaders"] )
			Directory.CreateDirectory( Path.Combine( folder, dir ) );
	}

	[TestCleanup]
	public void Remove() => Directory.Delete( folder, true );

	string Write( string path )
	{
		var full = Path.Combine( folder, path );
		File.WriteAllText( full, path );
		return full;
	}

	// The folders are kept as full paths, so on Windows what's found has backslashes where the test's paths have forward ones
	static void AssertSameFile( string expected, string found )
	{
		Assert.IsNotNull( found, $"{expected} wasn't found" );
		Assert.AreEqual( Path.GetFullPath( expected ), Path.GetFullPath( found ) );
	}

	ContentFiles Files()
	{
		var files = new ContentFiles( Path.Combine( folder, "core" ) );
		files.AddFallback( Path.Combine( folder, "transients" ) );
		files.Resolve = path => File.Exists( Path.Combine( folder, "mounted", path ) ) ? Path.Combine( folder, "mounted", path ) : null;
		return files;
	}

	[TestMethod]
	public void AnEngineFolderComesBeforeAGamesMountForAResource()
	{
		var engine = Write( "transients/materials/grass.vmat_c" );
		Write( "mounted/materials/grass.vmat_c" );
		AssertSameFile( engine, Files().Find( "materials/grass.vmat" ) );
	}

	[TestMethod]
	public void AGamesMountHasWhatTheEngineDoesnt()
	{
		var game = Write( "mounted/materials/rock.vmat_c" );
		AssertSameFile( game, Files().Find( "materials/rock.vmat" ) );
	}

	[TestMethod]
	public void TheEnginesOwnFoldersComeFirst()
	{
		var core = Write( "core/materials/grass.vmat_c" );
		Write( "transients/materials/grass.vmat_c" );
		Write( "mounted/materials/grass.vmat_c" );
		AssertSameFile( core, Files().Find( "materials/grass.vmat" ) );
	}

	[TestMethod]
	public void AGamesShaderShadowsOneInAnEngineFolder()
	{
		Write( "transients/shaders/water.shader_c" );
		var game = Write( "mounted/shaders/water.shader_c" );
		AssertSameFile( game, Files().Find( "shaders/water.shader", out var fromRoot ) );
		Assert.IsFalse( fromRoot );
	}
}
