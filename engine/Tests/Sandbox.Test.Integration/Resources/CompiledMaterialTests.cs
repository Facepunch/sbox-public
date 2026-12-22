using Borealis.Source2.Materials;
using Borealis.Source2.Resources;
using System;
using System.Collections.Generic;
using System.IO;

namespace ResourceTests;

[TestClass]
public class CompiledMaterialTests
{
	[TestMethod]
	public void CreatesMaterialFromCompiledContent()
	{
		var core = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core" );
		Verify( "materials/dev/reflectivity_30.vmat", path => File.ReadAllBytes( Path.Combine( core, path ) ) );
	}

	[TestMethod]
	public void CreatesMaterialFromRetailPackage()
	{
		var package = Environment.GetEnvironmentVariable( "SBOX_TEST_SOURCE2_VPK" );
		var material = Environment.GetEnvironmentVariable( "SBOX_TEST_SOURCE2_MATERIAL" );
		if ( string.IsNullOrEmpty( package ) || string.IsNullOrEmpty( material ) )
			Assert.Inconclusive( "Set SBOX_TEST_SOURCE2_VPK and SBOX_TEST_SOURCE2_MATERIAL to exercise an installed game's content." );

		using var vpk = VpkFile.Open( package );
		Verify( material, vpk.Read );
	}

	static void Verify( string path, Func<string, byte[]> read )
	{
		var bytes = read( path + "_c" );
		var file = MaterialFile.Read( bytes );
		var textures = new Dictionary<string, Texture>();
		try
		{
			var material = EngineMaterialServices.FromVmat( "test/compiled_material", file, "shaders/standard.shader", texturePath =>
			{
				if ( !textures.TryGetValue( texturePath, out var texture ) )
					textures.Add( texturePath, texture = EngineTextureServices.FromVtex( read( texturePath + "_c" ) ) );
				return texture;
			} );

			Assert.AreEqual( "shaders/standard.shader", material.ShaderName );
			Assert.IsTrue( textures.Count > 0 );
			foreach ( var (key, texturePath) in file.Textures )
				Assert.AreSame( textures[texturePath], material.GetTexture( key ), key );
			foreach ( var (key, value) in file.Floats )
				Assert.AreEqual( value, material.GetVector4( key ).x, key );
			foreach ( var (key, value) in file.IntAttributes )
				Assert.AreEqual( value, material.Attributes.GetInt( key ), key );
		}
		finally
		{
			foreach ( var texture in textures.Values ) texture.Dispose();
		}
	}
}
