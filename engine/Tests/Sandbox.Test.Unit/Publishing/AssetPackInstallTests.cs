using Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>
/// Installs the actual publisher output into a second temporary project's Assets directory.
/// </summary>
[TestClass]
public class AssetPackInstallTests
{
	string temporary;
	string cache;
	string assets;
	string target;
	string payload;
	AssetPackInstall pack;

	/// <summary>
	/// Stages a mixed pack with a nested author root, sidecars and a compiled-only texture.
	/// </summary>
	[TestInitialize]
	public async Task Initialize()
	{
		temporary = Directory.CreateTempSubdirectory( "asset-pack-install-" ).FullName;
		var author = Directory.CreateDirectory( Path.Combine( temporary, "author/Assets" ) ).FullName;
		var folder = Directory.CreateDirectory( Path.Combine( author, "surfaces/parquet" ) ).FullName;
		Directory.CreateDirectory( Path.Combine( folder, "nested" ) );
		File.WriteAllText( Path.Combine( folder, "wood.vmat" ), "wood" );
		File.WriteAllText( Path.Combine( folder, "wood.vmat.meta" ), """{"guid":"local-guid"}""" );
		File.WriteAllText( Path.Combine( folder, "nested/bake.vtex_c" ), "compiled-only" );
		File.WriteAllText( Path.Combine( folder, ".folderinfo" ), """{"Icon":"star","WorkshopId":"111"}""" );
		var content = await AssetPackContent.PrepareAsync( author, folder );
		cache = Path.Combine( temporary, "cache" );
		await content.Content.StageAsync( cache, default );
		File.WriteAllText( Path.Combine( cache, "Assets/surfaces/sibling.txt" ), "outside the root" );

		assets = Directory.CreateDirectory( Path.Combine( temporary, "consumer/Assets" ) ).FullName;
		payload = Path.Combine( cache, "Assets/surfaces/parquet" );
		pack = await AssetPackInstall.OpenAsync( cache, assets, default );
		target = Path.Combine( assets, pack.Root );
	}

	/// <summary>
	/// Removes the two temporary projects and their staged files.
	/// </summary>
	[TestCleanup]
	public void Cleanup() => Directory.Delete( temporary, true );

	/// <summary>
	/// Default and custom destinations preserve the published subtree and select metadata with its owner.
	/// </summary>
	[TestMethod]
	public void DefaultAndSelectiveRelocation()
	{
		var all = pack.Review( target, default );
		Assert.AreEqual( 4, all.Count );
		pack.Copy( target, all, new HashSet<string>(), default );
		Assert.AreEqual( "compiled-only", File.ReadAllText( Path.Combine( target, "nested/bake.vtex_c" ) ) );
		Assert.IsFalse( Directory.GetFiles( assets, "assetpack.json", SearchOption.AllDirectories ).Any() );
		Assert.IsTrue( pack.Review( target, default ).All( x => x.Local == x.Incoming ) );

		target = Path.Combine( assets, "imports/floors" );
		var partial = pack.Review( target, default ).Where( x => x.Entry.Owner == "wood.vmat" ).ToArray();
		Assert.AreEqual( 2, partial.Length );
		pack.Copy( target, partial, new HashSet<string>(), default );
		CollectionAssert.AreEquivalent( new[] { "wood.vmat", "wood.vmat.meta" }, Directory.GetFileSystemEntries( target ).Select( Path.GetFileName ).ToArray() );
	}

	/// <summary>
	/// Selecting a compiled-only sound includes the GUID sidecar named for its original WAV source.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public async Task CompiledSoundKeepsSourceMetadata()
	{
		File.WriteAllText( Path.Combine( payload, "Click.vsnd_c" ), "compiled sound" );
		File.WriteAllText( Path.Combine( payload, "click.WAV.meta" ), """{"guid":"sound-guid"}""" );

		// The unit runner has no native asset registry. Register the source and compiled sound extensions.
		const int typeId = int.MinValue;
		AssetType.AssetTypeCache.Add( typeId, new AssetType { FileExtension = "vsnd", AllFileExtensions = ["vsnd", "wav"] } );
		try
		{
			pack = await AssetPackInstall.OpenAsync( cache, assets, default );
			var review = pack.Review( target, default ).Where( x => x.Entry.Owner == "Click.vsnd_c" ).ToArray();
			pack.Copy( target, review, new HashSet<string>(), default );

			CollectionAssert.AreEquivalent( new[] { "Click.vsnd_c", "click.WAV.meta" },
				Directory.GetFiles( target ).Select( Path.GetFileName ).ToArray() );
		}
		finally
		{
			AssetType.AssetTypeCache.Remove( typeId );
		}
	}

	/// <summary>
	/// Raw .meta files survive publishing and installing. Owned sidecars allow editor JSON syntax
	/// and retain their GUID when their publishing settings are removed.
	/// </summary>
	[TestMethod]
	public async Task RoundTripMetadata()
	{
		var author = Path.Combine( temporary, "author", "Assets" );
		var folder = Path.Combine( author, pack.Root );
		byte[] raw = [0xff, 0x00, 0x42];
		File.WriteAllBytes( Path.Combine( folder, "external.meta" ), raw );
		File.WriteAllText( Path.Combine( folder, "wood.vmat.meta" ),
			"""{/* editor */ "Publish":{}, "GUID":"keep", "WORKSHOPID":123,}""", System.Text.Encoding.UTF8 );

		var content = await AssetPackContent.PrepareAsync( author, folder );
		await content.Content.StageAsync( cache, default );
		pack = await AssetPackInstall.OpenAsync( cache, assets, default );
		pack.Copy( target, pack.Review( target, default ), new HashSet<string>(), default );

		CollectionAssert.AreEqual( raw, File.ReadAllBytes( Path.Combine( target, "external.meta" ) ) );
		var metadata = JsonNode.Parse( File.ReadAllText( Path.Combine( target, "wood.vmat.meta" ) ) );
		Assert.IsTrue( JsonNode.DeepEquals( JsonNode.Parse( """{"GUID":"keep"}""" ), metadata ) );
	}

	/// <summary>
	/// Choosing the project Assets directory itself places files directly beneath it.
	/// </summary>
	[TestMethod]
	public void ExactAssetsDestination()
	{
		var review = pack.Review( assets, default );
		pack.Copy( assets, review, new HashSet<string>(), default );
		Assert.AreEqual( "wood", File.ReadAllText( Path.Combine( assets, "wood.vmat" ) ) );
		Assert.IsFalse( File.Exists( Path.Combine( assets, "sibling.txt" ) ) );
	}

	/// <summary>
	/// Change detection uses contents, even at equal length. Replacement preserves a local publishing link.
	/// </summary>
	[TestMethod]
	public void KeepReplaceAndRecheck()
	{
		Directory.CreateDirectory( target );
		var file = Path.Combine( target, "wood.vmat" );
		var info = Path.Combine( target, ".folderinfo" );
		File.WriteAllText( file, "edit" );
		File.WriteAllText( info, """{"Icon":"old","WorkshopId":"987"}""" );
		File.WriteAllText( Path.Combine( target, "mine.txt" ), "unrelated" );
		File.WriteAllText( Path.Combine( payload, ".folderinfo" ), """{"Icon":"new","workSHOPid":"bad"}""" );
		File.WriteAllText( Path.Combine( payload, "wood.vmat.meta" ), """{"guid":"local-guid","publish":{"workshopid":"bad"},"WorkshopId":"bad"}""" );
		var review = pack.Review( target, default );
		Assert.AreEqual( 2, review.Count( x => x.Conflict ) );
		pack.Copy( target, review, new HashSet<string>(), default );
		Assert.AreEqual( "edit", File.ReadAllText( file ) );
		review = pack.Review( target, default );
		var replace = review.Where( x => x.Conflict ).Select( x => x.Entry.Path ).ToHashSet();
		File.WriteAllText( file, "late" );
		Assert.ThrowsException<IOException>( () => pack.Copy( target, review, replace, default ) );
		Assert.AreEqual( "late", File.ReadAllText( file ) );
		pack.Copy( target, pack.Review( target, default ), replace, default );
		var json = JsonNode.Parse( File.ReadAllText( info ) );
		Assert.AreEqual( "987", (string)json["WorkshopId"] );
		Assert.AreEqual( "new", (string)json["Icon"] );
		Assert.IsNull( json["workSHOPid"] );
		Assert.AreEqual( """{"guid":"local-guid"}""", File.ReadAllText( file + ".meta" ) );
		Assert.AreEqual( "unrelated", File.ReadAllText( Path.Combine( target, "mine.txt" ) ) );
	}

	/// <summary>
	/// A cancellation or failure after committing multiple files restores prior bytes and removes only new files.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void InterruptedCopy( bool cancel )
	{
		Directory.CreateDirectory( target );
		var info = Path.Combine( target, ".folderinfo" );
		File.WriteAllText( info, "{}" );
		var review = pack.Review( target, default );
		using var cts = new CancellationTokenSource();
		void Install() => pack.Copy( target, review, new HashSet<string> { ".folderinfo" }, cts.Token, count =>
		{
			if ( count != 2 ) return;
			if ( cancel ) cts.Cancel();
			else throw new IOException( "Interrupted" );
		} );

		if ( cancel ) Assert.ThrowsException<OperationCanceledException>( Install );
		else Assert.ThrowsException<IOException>( Install );
		CollectionAssert.AreEqual( new[] { info }, Directory.GetFileSystemEntries( target ) );
		Assert.AreEqual( "{}", File.ReadAllText( info ) );
	}

	/// <summary>
	/// Unsupported manifests, traversal and ambiguous path components never produce an install plan.
	/// </summary>
	[TestMethod]
	[DataRow( 2, "surfaces/parquet" )]
	[DataRow( 1, "../consumer" )]
	[DataRow( 1, "/absolute" )]
	[DataRow( 1, "C:/external" )]
	[DataRow( 1, "surfAces/parquet" )]
	[DataRow( 1, "surfaces/parquet." )]
	[DataRow( 1, "surfaces/CON" )]
	public async Task RejectManifest( int version, string root )
	{
		File.WriteAllText( Path.Combine( cache, "assetpack.json" ), JsonSerializer.Serialize( new { Version = version, Root = root } ) );
		try
		{
			await AssetPackInstall.OpenAsync( cache, assets, default );
			Assert.Fail( "Accepted an invalid manifest." );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException ) { }
	}

	/// <summary>
	/// Refuses destination aliases, file/directory collisions and paths outside the project.
	/// </summary>
	[TestMethod]
	public async Task RejectUnsafeDestination()
	{
		Directory.CreateDirectory( target );
		File.WriteAllText( Path.Combine( target, "WOOD.vmat" ), "mine" );
		Assert.ThrowsException<IOException>( () => pack.Review( target, default ) );
		File.Delete( Path.Combine( target, "WOOD.vmat" ) );
		File.WriteAllText( Path.Combine( target, "nested" ), "mine" );
		Assert.ThrowsException<IOException>( () => pack.Review( target, default ) );
		Assert.ThrowsException<InvalidDataException>( () => pack.Review( cache, default ) );
		File.WriteAllText( Path.Combine( cache, "assetpack.json" ), "{" );
		try
		{
			await AssetPackInstall.OpenAsync( cache, assets, default );
			Assert.Fail( "Accepted malformed JSON." );
		}
		catch ( JsonException ) { }
	}
}
