using Borealis.Source2;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Where tests keep what they compile. Slang surfaces take seconds each, so tests share the backend's disk cache
/// (<c>game/.source2/borealissurfaces</c>), and source files a test writes go to a fixed folder of its own under
/// <c>game/.source2</c> rather than a new temporary one, so their compiles are found again on the next run (the test may
/// still delete them: the next run writes the same text). An entry is used only while the compiler, the source and
/// everything it read are unchanged, so a test reads what a compile now makes.
/// </summary>
static class Fixtures
{
	static string Game => ContentFiles.FindGame().Roots.FirstOrDefault() is { } core ? Path.GetDirectoryName( core ) : null;

	/// <summary>The backend's surface cache (<c>SurfaceShaders.CacheFolder</c>'s default).</summary>
	public static string SurfaceCache => Path.Combine( Game, ".source2", "borealissurfaces" );

	/// <summary>
	/// The test project's own compiled vfx shaders (<c>Content/shaders/*.shader_c</c>: engine shaders from before they were
	/// Slang, checked in as frozen test data for the reader package shaders need). Nothing compiles vfx any more. They sit
	/// alone, as a package ships them: a <c>.shader</c> beside one would be its module. Null outside a checkout.
	/// </summary>
	public static string CompiledShaderRoot => Game is { } game ? Path.Combine( Path.GetDirectoryName( game ), "engine", "Tests", "Borealis.Vulkan.Test", "Content" ) : null;

	/// <summary>The VFX sources of <see cref="CompiledShaderRoot"/>'s compiles (<c>Content/vfx/*.shader</c>), kept as converter input. Null outside a checkout.</summary>
	public static string VfxSourceRoot => CompiledShaderRoot is { } root ? Path.Combine( root, "vfx" ) : null;

	/// <summary>
	/// The game's content with <see cref="CompiledShaderRoot"/> searched first, so <c>shaders/line.shader</c> and the other
	/// fixtures resolve to their compiled files. Inconclusive when they aren't compiled.
	/// </summary>
	public static ContentFiles WithCompiledShaders()
	{
		var root = CompiledShaderRoot;
		var line = root is null ? null : Path.Combine( root, "shaders", "line.shader_c" );
		if ( line is null || !File.Exists( line ) ) Missing.Content( "The test shaders' compiled files aren't there (checked in under Content/shaders)" );
		if ( IsLfsPointer( line ) ) Missing.Content( "The test shaders under Content/shaders are Git LFS pointers, not their files: run git lfs pull" );
		var game = ContentFiles.FindGame();
		var files = new ContentFiles( [root, .. game.Roots] );
		foreach ( var fallback in game.Fallbacks ) files.AddFallback( fallback );
		return files;
	}

	/// <summary>Whether <paramref name="path"/> is a Git LFS pointer, checked out without its content.</summary>
	public static bool IsLfsPointer( string path )
	{
		Span<byte> head = stackalloc byte[24];
		using var file = File.OpenRead( path );
		return file.Read( head ) == head.Length && head.SequenceEqual( "version https://git-lfs."u8 );
	}

	/// <summary>
	/// <c>materials/default/rope01.vmat</c>'s colour, normal and roughness-metalness-occlusion textures, as its compiled
	/// material names them: a generated texture's name is a hash of how it was made, which the material compiler decides.
	/// Inconclusive when it isn't compiled.
	/// </summary>
	public static (string Color, string Normal, string Rma) Rope
	{
		get
		{
			var path = ContentFiles.FindGame().Find( "materials/default/rope01.vmat" ) ?? throw Missing.ContentError( "materials/default/rope01.vmat isn't compiled" );
			var material = Borealis.Source2.Materials.MaterialFile.Load( path );
			string Texture( string name ) => material.Textures.TryGetValue( name, out var texture ) ? texture : throw Missing.ContentError( $"rope01.vmat has no {name}" );
			return (Texture( "g_tColor" ), Texture( "g_tNormal" ), Texture( "g_tRma" ));
		}
	}

	/// <summary>The game's core folder (<c>game/core</c>).</summary>
	public static string Core => ContentFiles.FindGame().Roots.FirstOrDefault();

	/// <summary>A test's own folder for the files it writes, at the same path every run.</summary>
	public static string Folder( string name )
	{
		var folder = Path.Combine( Game, ".source2", "borealis-vulkan-tests", name );
		Directory.CreateDirectory( folder );
		return folder;
	}
}
