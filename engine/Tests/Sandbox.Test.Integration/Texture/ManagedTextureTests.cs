using System;

namespace TextureTests;

/// <summary>
/// Textures hold nothing of Source 2's: a loaded one is its compiled file, one made at run time is what made it, and what
/// holds a texture (a material, render attributes) holds the managed texture.
/// </summary>
[TestClass]
public class ManagedTextureTests
{
	[TestMethod]
	public void LoadedTextureIsDescribedByItsFile()
	{
		// Compiled textures load only where something draws (Texture.TryToLoad): SBOX_TEST_GRAPHICS=1
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var texture = Texture.Load( "dev/env_cubemap_black.vtex" );

		Assert.IsNotNull( texture );
		Assert.IsTrue( texture.IsValid );
		Assert.IsFalse( texture.IsError );
		Assert.AreEqual( "dev/env_cubemap_black.vtex", texture.ResourcePath );
		Assert.IsTrue( texture.Width > 0 && texture.Height > 0, $"{texture.Width}x{texture.Height}" );
		Assert.AreEqual( 6, texture.Depth, "a cube" );
		Assert.AreSame( texture, Texture.Load( "dev/env_cubemap_black.vtex" ) );
	}

	[TestMethod]
	public void MissingTextureIsAnError()
	{
		// Compiled textures load only where something draws (Texture.TryToLoad): SBOX_TEST_GRAPHICS=1
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var texture = Texture.Load( $"textures/missing_{Guid.NewGuid():N}.vtex", false );

		Assert.IsNotNull( texture, "an error texture, as Source 2 gave" );
		Assert.IsTrue( texture.IsError );
	}

	[TestMethod]
	public void DisposedTextureIsInvalid()
	{
		var texture = Texture.Create( 4, 4 ).Finish();
		Assert.IsTrue( texture.IsValid );
		Assert.IsFalse( texture.IsError );

		texture.Dispose();

		Assert.IsFalse( texture.IsValid );
		Assert.IsTrue( texture.IsError );
	}

	[TestMethod]
	public void RenderTargetInACompressedFormatIsNotMade()
	{
		Assert.IsNull( Texture.CreateRenderTarget().WithFormat( ImageFormat.DXT1 ).WithSize( 16, 16 ).Create() );
		Assert.IsNotNull( Texture.CreateRenderTarget().WithFormat( ImageFormat.RGBA16161616F ).WithSize( 16, 16 ).Create() );
	}

	[TestMethod]
	public void NamedTextureMadeAgainAfterDisposeIsNew()
	{
		var name = $"runtime/remade_{Guid.NewGuid():N}";
		var first = Texture.Create( 8, 8 ).WithName( name ).WithAnonymous( false ).Finish();
		first.Dispose();

		var second = Texture.Create( 16, 16 ).WithName( name ).WithAnonymous( false ).Finish();

		Assert.AreNotSame( first, second );
		Assert.AreEqual( 16, second.Width );
	}

	[TestMethod]
	public void MaterialAttributesKeepTexturesSetInCode()
	{
		var material = Material.Load( "materials/dev/primary_white.vmat" ).CreateCopy();
		var texture = Texture.Create( 2, 2 ).Finish();

		material.Attributes.Set( "ManagedTextureTest", texture );
		Assert.AreSame( texture, material.Attributes.GetTexture( "ManagedTextureTest" ) );

		material.Attributes.Set( "ManagedTextureTest", (Texture)null );
		Assert.IsNull( material.Attributes.GetTexture( "ManagedTextureTest" ) );
	}

	[TestMethod]
	public void MaterialTextureReadsBackWhatCodeSet()
	{
		var material = Material.Load( "materials/dev/primary_white.vmat" ).CreateCopy();
		var original = material.GetTexture( "g_tColor" );
		var texture = Texture.Create( 2, 2 ).Finish();

		Assert.IsNotNull( original, "the material's own colour texture" );
		Assert.AreSame( original, material.GetTexture( "g_tColor" ), "found again" );

		material.Set( "g_tColor", texture );

		Assert.AreSame( texture, material.GetTexture( "g_tColor" ) );
	}

	[TestMethod]
	public void MaterialTexturesArriveByTheirFile()
	{
		// Native hands over a texture's compiled file name, never a handle
		var material = Material.Load( "materials/dev/primary_white.vmat" );
		var color = material.GetTexture( "g_tColor" );

		Assert.IsNotNull( color );
		Assert.IsFalse( color.IsError );
		Assert.IsTrue( color.SourceName?.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) == true, color.SourceName );
		Assert.IsNull( material.GetTexture( $"NoSuchParameter{Guid.NewGuid():N}" ) );

		var first = material.FirstTexture;
		Assert.IsNotNull( first );
		Assert.IsFalse( string.IsNullOrEmpty( first.ResourcePath ), "known by its file's path" );
	}
}
