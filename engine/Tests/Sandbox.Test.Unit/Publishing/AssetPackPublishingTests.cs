using Editor;
using Sandbox;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>
/// Exercises the disk payload, Workshop submission and local recovery for asset packs.
/// </summary>
[TestClass]
public class AssetPackPublishingTests
{
	string root;
	string assets;
	string folder;
	string temporary;

	/// <summary>
	/// Build a mixed-case authoring folder with a raw input, a source/compiled pair and a compiled-only bake.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		root = Directory.CreateTempSubdirectory( "assetpack-" ).FullName;
		temporary = Path.Combine( root, ".sbox" );
		assets = Path.Combine( root, "Assets" );
		folder = Path.Combine( assets, "Parent", "My Pack" );
		Directory.CreateDirectory( Path.Combine( folder, "Nested" ) );
		Write( "Nested/Original.psd", "raw" );
		Write( "Tile.vmat", "source" );
		Write( "Tile.vmat_c", "compiled from source" );
		Write( "Tile.vmat.meta", """{"guid":"keep","import":{"scale":2},"publish":{"config":1},"WorkshopId":123}""" );
		Write( ".folderinfo", """{"Color":"blue","WorkshopId":"123"}""" );
		Write( "Nested/.folderinfo", """{"Icon":"folder","WorkshopId":"456"}""" );
		Write( "LinkOnly/.folderinfo", """{"WorkshopId":"789"}""" );
		Write( "Nested/Bake.vtex_c", "compiled only" );
		Write( "scene.vmap_autosave", "backup" );
		Write( "Map_bakeresourcecache/large.bin", "cache" );
		Write( "Deleted.txt.meta", """{"guid":"orphan","publish":{"WorkshopId":123}}""" );
	}

	void Write( string name, string data )
	{
		var path = Path.Combine( folder, name );
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		File.WriteAllText( path, data );
	}

	/// <summary>
	/// Remove only this test's temporary project.
	/// </summary>
	[TestCleanup]
	public void Cleanup() => Directory.Delete( root, true );

	/// <summary>
	/// Staged bytes, paths and lengths match the review. Sanitization leaves all original sidecars intact.
	/// </summary>
	[TestMethod]
	public async Task StageMatchesReview()
	{
		var pack = await AssetPackContent.PrepareAsync( assets, folder );
		var stage = Path.Combine( temporary, "content" );
		await pack.Content.StageAsync( stage, default );
		var staged = Directory.GetFiles( stage, "*", SearchOption.AllDirectories ).ToDictionary(
			x => Path.GetRelativePath( stage, x ).Replace( '\\', '/' ), x => new FileInfo( x ).Length );
		CollectionAssert.AreEquivalent( pack.Content.Files.Select( x => x.Name ).ToArray(), staged.Keys.ToArray() );
		Assert.AreEqual( staged.Values.Sum(), pack.Content.Size );
		foreach ( var file in pack.Content.Files ) Assert.AreEqual( file.Size, staged[file.Name] );

		Assert.AreEqual( 7, staged.Count );
		Assert.AreEqual( "Parent/My Pack", (string)JsonNode.Parse( File.ReadAllText( Path.Combine( stage, "assetpack.json" ) ) )["Root"] );
		const string prefix = "Assets/Parent/My Pack/";
		Assert.AreEqual( prefix + "Nested/Bake.vtex_c", pack.Content.Files.Single( x => x.CompiledOnly ).Name );
		Assert.AreEqual( "compiled only", File.ReadAllText( Path.Combine( stage, prefix, "Nested/Bake.vtex_c" ) ) );
		Assert.AreEqual( "raw", File.ReadAllText( Path.Combine( stage, prefix, "Nested/Original.psd" ) ) );
		Assert.AreEqual( "source", File.ReadAllText( Path.Combine( stage, prefix, "Tile.vmat" ) ) );
		foreach ( var name in new[] { ".folderinfo", "Nested/.folderinfo", "Tile.vmat.meta" } )
		{
			var original = JsonNode.Parse( File.ReadAllText( Path.Combine( folder, name ) ) ).AsObject();
			Assert.IsTrue( original.Remove( "WorkshopId" ) );
			original.Remove( "publish" );
			Assert.IsTrue( JsonNode.DeepEquals( original, JsonNode.Parse( File.ReadAllText( Path.Combine( stage, prefix, name ) ) ) ) );
		}
	}

	/// <summary>
	/// Resolve imported sources by the registry's compiled path, including a source in another folder.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public async Task ImportedSourcesAndExternalInputs()
	{
		var registry = (ConcurrentDictionary<string, Asset>)typeof( AssetSystem )
			.GetField( "assetsByPath", BindingFlags.NonPublic | BindingFlags.Static ).GetValue( null );
		var localSource = Path.Combine( folder, "Inside.wav" );
		var externalSource = Path.Combine( assets, "Outside.wav" );
		File.WriteAllText( localSource, "wave" );
		File.WriteAllText( externalSource, "wave" );
		var registered = new List<string>();
		try
		{
			foreach ( var source in new[] { localSource, externalSource } )
			{
				var name = Path.GetFileNameWithoutExtension( source ) + ".vsnd_c";
				var compiled = Path.Combine( folder, name ).Replace( '\\', '/' );
				File.WriteAllText( compiled, "compiled" );
				Assert.IsTrue( registry.TryAdd( compiled, new MountAsset( 1, null, null ) { AbsoluteSourcePath = source } ) );
				registered.Add( compiled );
			}

			var pack = await AssetPackContent.PrepareAsync( assets, folder );
			Assert.IsFalse( pack.Content.Files.Any( x => x.Name.EndsWith( ".vsnd_c" ) ) );
			Assert.IsTrue( pack.Content.Files.Any( x => x.Name.EndsWith( "/Inside.wav" ) ) );
			Assert.IsFalse( pack.Content.Files.Any( x => x.Name.EndsWith( "/Outside.wav" ) ) );
			Assert.AreEqual( new AssetPackContent.MissingInput( "Assets/Parent/My Pack/Outside.vsnd_c", externalSource ), pack.MissingInputs.Single() );
		}
		finally
		{
			foreach ( var key in registered ) registry.TryRemove( key, out _ );
		}
	}

	/// <summary>
	/// A reserved ID survives a failed submit. A confirmed ID survives a failed local save and a reopened publisher.
	/// Renaming the parent then republishing replaces the old file set on the same item.
	/// </summary>
	[TestMethod]
	public async Task RetriesAndRenamesKeepTheItem()
	{
		const ulong remoteId = 18446744073709551610;
		var attempts = 0;
		var paths = new List<string>();
		var failSave = true;
		var link = "test-link";
		ulong ReadId( string path ) => File.Exists( Path.Combine( path, link ) ) ? ulong.Parse( File.ReadAllText( Path.Combine( path, link ) ) ) : 0;
		void SaveId( string path, ulong value )
		{
			if ( failSave ) throw new IOException( "Read only" );
			File.WriteAllText( Path.Combine( path, link ), value.ToString() );
		}

		Task<ulong> Submit( ulong id, string content, string preview, AssetPackPublisher.Details details, Action<ulong> reserve, CancellationToken cancel )
		{
			paths.Add( content );
			Assert.IsTrue( Path.GetRelativePath( temporary, content ).StartsWith( "workshop" ) );
			if ( attempts++ == 0 )
			{
				Assert.AreEqual( 0UL, id );
				reserve( remoteId );
				throw new IOException( "Steam didn't accept the upload" );
			}

			Assert.AreEqual( remoteId, id );
			if ( attempts == 2 )
			{
				CollectionAssert.Contains( details.Tags.ToArray(), "assetpack" );
				Assert.AreEqual( Storage.Visibility.Unlisted, details.Visibility );
			}
			else
			{
				Assert.IsNull( details.Tags );
				Assert.IsNull( details.Visibility );
				Assert.IsTrue( File.Exists( Path.Combine( content, "Assets/Moved/My Pack/New.txt" ) ) );
				Assert.IsFalse( Directory.GetFiles( content, "Original.psd", SearchOption.AllDirectories ).Any() );
			}

			return Task.FromResult( remoteId );
		}

		AssetPackPublisher Open() => new( folder, temporary, ReadId, SaveId, Submit );
		var pack = await AssetPackContent.PrepareAsync( assets, folder );
		var first = new AssetPackPublisher.Details( "My Pack", "", null, null, "", null );
		var session = Open();
		await Assert.ThrowsExceptionAsync<IOException>( () => session.PublishAsync( pack.Content, first, default ) );
		Assert.AreEqual( 0UL, ReadId( folder ) );
		session = Open();
		Assert.AreEqual( remoteId, session.ItemId );
		var error = await Assert.ThrowsExceptionAsync<IOException>( () => session.PublishAsync( pack.Content, first, default ) );
		StringAssert.Contains( error.Message, remoteId.ToString() );
		Assert.IsTrue( Open().NeedsLink );

		var previousFolder = folder;
		Directory.Move( Path.Combine( assets, "Parent" ), Path.Combine( assets, "Moved" ) );
		Directory.CreateDirectory( previousFolder );
		Assert.AreEqual( 0UL, Open().ItemId, "A different folder at the old path must have its own identity." );

		folder = Path.Combine( assets, "Moved", "My Pack" );
		failSave = false;
		await Open().PublishAsync( null, null, default );
		Assert.AreEqual( 2, attempts );
		Assert.AreEqual( remoteId, ReadId( folder ) );
		Write( "New.txt", "new" );
		File.Delete( Path.Combine( folder, "Nested/Original.psd" ) );

		pack = await AssetPackContent.PrepareAsync( assets, folder );
		session = Open();
		Assert.AreEqual( remoteId, session.ItemId );
		await session.PublishAsync( pack.Content, first with { Tags = ["custom", "assetpack"] }, default );
		Assert.AreEqual( 3, attempts );
		Assert.AreEqual( attempts, paths.Distinct().Count() );
		Assert.IsFalse( paths.Any( Directory.Exists ) );

		session = Open();
		session.PublishAsNew();
		Assert.AreEqual( 0UL, session.ItemId );
		Assert.AreEqual( remoteId, ReadId( folder ) );
	}

	/// <summary>
	/// Simultaneous attempts for one folder cannot both create an item, and cancellation does not submit.
	/// </summary>
	[TestMethod]
	public async Task OverlapAndCancellation()
	{
		var pack = await AssetPackContent.PrepareAsync( assets, folder );
		var entered = new TaskCompletionSource();
		var finish = new TaskCompletionSource<ulong>();
		var calls = 0;
		Task<ulong> Submit( ulong id, string content, string preview, AssetPackPublisher.Details details, Action<ulong> allocated, CancellationToken cancel )
		{
			calls++;
			entered.SetResult();
			return finish.Task;
		}

		AssetPackPublisher Open() => new( folder, temporary, _ => 0, ( _, _ ) => { }, Submit );
		var first = new AssetPackPublisher.Details( "First", "", null, null, "", null );
		await Assert.ThrowsExceptionAsync<OperationCanceledException>( () => Open().PublishAsync( pack.Content, first, new CancellationToken( true ) ) );
		var active = Open().PublishAsync( pack.Content, first, default );
		await entered.Task;
		await Assert.ThrowsExceptionAsync<IOException>( () => Open().PublishAsync( pack.Content, first, default ) );
		finish.SetResult( 123 );
		await active;
		Assert.AreEqual( 1, calls );
	}
}
