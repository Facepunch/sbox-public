using System.Collections.Generic;
using System.Text.Json.Nodes;
using Sandbox;

namespace ServicesTests;

/// <summary>
/// Paths in serialized json resolve to the mounted packages that provide them, so the packages can be
/// listed as references and installed wherever the json is loaded again.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CloudResolveTest
{
	readonly List<PackageManager.ActivePackage> mounted = [];

	PackageManager.ActivePackage Mount( string ident, string typeName, string primaryAsset, params string[] files )
	{
		var package = new RemotePackage
		{
			Org = new Package.Organization { Ident = "fixture" },
			Ident = ident,
			TypeName = typeName,
			Version = new PackageRevision()
		};

		package.UseMeta( new JsonObject { ["PrimaryAsset"] = primaryAsset }.ToJsonString() );

		var content = new MemoryFileSystem();
		foreach ( var file in files )
		{
			content.CreateDirectory( System.IO.Path.GetDirectoryName( file ) );
			content.WriteAllBytes( file, [0] );
		}

		var fileSystem = new AggregateFileSystem();
		fileSystem.Mount( content );

		var active = new PackageManager.ActivePackage();
		typeof( PackageManager.ActivePackage ).GetProperty( nameof( active.Package ) ).SetValue( active, package );
		typeof( PackageManager.ActivePackage ).GetProperty( nameof( active.FileSystem ) ).SetValue( active, fileSystem );

		PackageManager.ActivePackages.Add( active );
		mounted.Add( active );

		return active;
	}

	[TestCleanup]
	public void Cleanup()
	{
		foreach ( var active in mounted )
		{
			PackageManager.ActivePackages.Remove( active );
			active.DisposeFileSystems();
		}
	}

	[TestMethod]
	public void PrimaryAsset_ResolvesToItsPackage()
	{
		var model = Mount( "chair", "model", "models/chair.vmdl", "models/chair.vmdl_c" );

		var packages = Cloud.ResolvePrimaryAssetsFromJson( JsonNode.Parse( """{ "Model": "models/chair.vmdl" }""" ) );

		CollectionAssert.AreEqual( new[] { model.Package }, packages );
	}

	/// <summary>
	/// A clothing package's primary asset is its .clothing file, but a recorded renderer only references its model.
	/// </summary>
	[TestMethod]
	public void ShippedAsset_ResolvesToItsPackage()
	{
		var clothing = Mount( "jacket", "clothing", "clothing/jacket/jacket.clothing",
			"clothing/jacket/jacket.clothing_c", "clothing/jacket/jacket_m_human.vmdl_c" );

		var packages = Cloud.ResolveAssetPackagesFromJson( [JsonNode.Parse( """{ "Model": "clothing/jacket/jacket_m_human.vmdl" }""" )], Cloud.ResolveAssetPackage );

		CollectionAssert.AreEqual( new[] { clothing.Package }, packages );
	}

	[TestMethod]
	public void ShippedAsset_IsNotAPrimaryAsset()
	{
		Mount( "jacket", "clothing", "clothing/jacket/jacket.clothing",
			"clothing/jacket/jacket.clothing_c", "clothing/jacket/jacket_m_human.vmdl_c" );

		var packages = Cloud.ResolvePrimaryAssetsFromJson( JsonNode.Parse( """{ "Model": "clothing/jacket/jacket_m_human.vmdl" }""" ) );

		Assert.AreEqual( 0, packages.Length );
	}

	/// <summary>
	/// A movie resolves every block's value together, and repeated paths only resolve once.
	/// </summary>
	[TestMethod]
	public void SeveralNodes_ResolveTogether()
	{
		var chair = Mount( "chair", "model", "models/chair.vmdl", "models/chair.vmdl_c" );
		var clothing = Mount( "jacket", "clothing", "clothing/jacket/jacket.clothing", "clothing/jacket/jacket_m_human.vmdl_c" );

		var packages = Cloud.ResolveAssetPackagesFromJson(
		[
			JsonValue.Create( "models/chair.vmdl" ),
			JsonValue.Create( "clothing/jacket/jacket_m_human.vmdl" ),
			JsonValue.Create( "models/chair.vmdl" )
		], Cloud.ResolveAssetPackage );

		CollectionAssert.AreEquivalent( new[] { chair.Package, clothing.Package }, packages );
	}

	/// <summary>
	/// Make sure we don't throw when encountering strings that are invalid paths.
	/// </summary>
	[TestMethod]
	[DataRow( "Do not press.\nRepairs scheduled." )]
	[DataRow( "..." )]
	[DataRow( "../../models/chair.vmdl" )]
	[DataRow( "models/../../chair.vmdl" )]
	public void InvalidPath_IsNotResolved( string text )
	{
		Mount( "chair", "model", "models/chair.vmdl", "models/chair.vmdl_c" );

		var packages = Cloud.ResolveAssetPackagesFromJson( [JsonValue.Create( text )], Cloud.ResolveAssetPackage );

		Assert.AreEqual( 0, packages.Length );
	}

	[TestMethod]
	public void GameContent_IsNotResolved()
	{
		Mount( "game", "game", null, "models/prop.vmdl_c" );

		var packages = Cloud.ResolveAssetPackagesFromJson( [JsonNode.Parse( """{ "Model": "models/prop.vmdl" }""" )], Cloud.ResolveAssetPackage );

		Assert.AreEqual( 0, packages.Length );
	}
}
