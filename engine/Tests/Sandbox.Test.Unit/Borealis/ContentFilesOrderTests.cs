using System;
using System.IO;
using Borealis.Content;
using Borealis.Vulkan;
using static Borealis.Content.ContentFiles;
using static BorealisTests.PrivatePlayerMessage;

namespace BorealisTests;

// FindGame and PlayerMessage are the ones the Vulkan backend starts with: its own, by these nearer usings, else those above
using static Sandbox.BorealisVulkanRenderBackend;
using static Sandbox.BorealisVulkanStartup;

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
		foreach ( var dir in (string[])["core/materials", "transients/materials", "transients/shaders", "mounted/materials", "mounted/shaders", "executable/core/shaders", "engine/core/shaders"] )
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

	/// <summary>The Vulkan backend's content, with the executable in one of the folders made above and the engine in another.</summary>
	ContentFiles VulkanContent( string executable, string engine )
	{
		EngineFileSystem.Initialize( $"{folder}/{engine}", skipBaseFolderInit: true );
		try
		{
			return FindGame( $"{folder}/{executable}" );
		}
		finally
		{
			EngineFileSystem.Shutdown();
		}
	}

	/// <summary>
	/// The Vulkan backend's content is in the engine's own folder, whatever's above the executable, else by the executable. With
	/// core/shaders in neither, a start fails as it reads the engine's shaders ahead, and the player's told to verify the game's
	/// files, as no driver brings a folder back. Another failure still has them update their drivers. Each keeps its own cause.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void VulkanContentIsTheEnginesElseTheExecutablesElseTheGameNeedsVerifying()
	{
		var engine = Write( "engine/core/shaders/water.shader_c" );
		var executable = Write( "executable/core/shaders/water.shader_c" );
		AssertSameFile( engine, VulkanContent( executable: "mounted", engine: "engine" ).Find( "shaders/water.shader" ) );
		AssertSameFile( engine, VulkanContent( executable: "executable/core", engine: "engine" ).Find( "shaders/water.shader" ) );
		AssertSameFile( executable, VulkanContent( executable: "executable", engine: "mounted" ).Find( "shaders/water.shader" ) );

		// Content with no folders is what's found when neither has core/shaders. Searching for it here would go on above the test's folder
		var missing = Assert.ThrowsException<InvalidOperationException>( () => { new Borealis.Backend.PassModules( null, new ContentFiles(), null ).Warm(); } );
		var failure = BorealisVulkanStartup.AsStartupFailure( missing, null );
		Assert.AreSame( missing, failure.InnerException );
		Assert.AreEqual( missing.Message, failure.Message );

		// The same when the GPU it was starting on is known, which any other failure's message is about
		var named = new GpuException( failure.Message, failure.Stage, [new GpuAdapterProblem( "Test GPU", 1, 2, "3.4", "1.3", missing.Message )], missing );
		foreach ( var told in (string[])[PlayerMessage( failure ), PlayerMessage( named )] )
		{
			StringAssert.Contains( told, "Verify integrity of game files" );
			Assert.IsFalse( told.Contains( "driver" ), told );
		}

		foreach ( var other in (Exception[])[new GpuException( "vkCreateDevice failed: ErrorInitializationFailed" ), new InvalidOperationException( "the shader records aren't this build's" )] )
		{
			var otherFailure = BorealisVulkanStartup.AsStartupFailure( other, null );
			Assert.AreSame( other, otherFailure.InnerException );

			var told = PlayerMessage( otherFailure );
			StringAssert.Contains( told, other.Message );
			StringAssert.Contains( told, "latest graphics drivers" );
			Assert.IsFalse( told.Contains( "Verify integrity" ), told );
		}
	}
}

/// <summary>
/// Stands in for the startup's <c>PlayerMessage</c> in a build that keeps it private, only so the test above compiles there. The
/// test fails on that build's content before it asks for a message.
/// </summary>
static class PrivatePlayerMessage
{
	internal static string PlayerMessage( GpuException failure ) => null;
}
