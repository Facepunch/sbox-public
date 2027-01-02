using Sandbox;
using Sandbox.Network;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ServicesTests;

[TestClass]
public class WorkshopPackageTest
{
	/// <summary>
	/// Existing hosts and clients exchange the same binary Workshop requirement for each metadata type name.
	/// </summary>
	[TestMethod]
	[DataRow( "map", 0 )]
	[DataRow( "game", 1 )]
	[DataRow( "addon", 2 )]
	public void WorkshopRequirementWireFormat( string typeName, int wireValue )
	{
		var table = new StringTable( "WorkshopItems", true );
		var data = table.Set( "42", new WorkshopItems.ItemInfo { Id = 42, TypeName = typeName, Version = 123, ResourcesReady = true } ).Data;

		Assert.AreEqual( 32, data.Length );
		Assert.AreEqual( 42UL, BitConverter.ToUInt64( data, 0 ) );
		Assert.AreEqual( wireValue, BitConverter.ToInt32( data, 8 ) );
		Assert.AreEqual( 123L, BitConverter.ToInt64( data, 16 ) );
		Assert.AreEqual( (byte)1, data[24] );
		Assert.AreEqual( typeName, table.Entries["42"].Read<WorkshopItems.ItemInfo>().TypeName );
	}

	/// <summary>
	/// Only snapshots fresh enough for the install check can replace a per-item Steam request.
	/// </summary>
	[TestMethod]
	public void InstallChecksRequireRecentWorkshopDetails()
	{
		var cache = new Storage.WorkshopItemCache();
		var item = new Storage.QueryItem { Id = 123, Title = "Addon" };
		var cutoff = Storage.WorkshopItemCache.OldestResponse( 30 );

		cache.Store( [item], cutoff - 1 );
		Assert.IsNotNull( cache.Find( item.Id ) );
		Assert.IsNull( cache.Find( item.Id, cutoff ) );

		cache.Store( [item], cutoff );
		Assert.IsNotNull( cache.Find( item.Id, cutoff ) );
		Assert.IsNull( cache.Find( 456, cutoff ) );

		cache.MarkChanged( [item.Id] );
		Assert.IsNull( cache.Find( item.Id, cutoff ) );
	}

	/// <summary>
	/// A query already in flight or permitted to use older Steam data cannot overwrite a confirmed edit.
	/// </summary>
	[TestMethod]
	public void ChangedItemsRequireFreshSteamDetails()
	{
		var cache = new Storage.WorkshopItemCache();
		var item = new Storage.QueryItem { Id = 123, Title = "Before" };
		cache.Store( [item], Storage.WorkshopItemCache.OldestResponse( 0 ) );
		Assert.AreEqual( "Before", cache.Find( item.Id ).Title );

		var stale = Storage.WorkshopItemCache.OldestResponse( 60 );
		cache.MarkChanged( [item.Id] );
		cache.Store( [item], stale );
		Assert.IsNull( cache.Find( item.Id ) );
		Assert.AreEqual( 0, cache.GetCacheAge( [item.Id], 60 ) );
		Assert.AreEqual( 60, cache.GetCacheAge( [456], 60 ) );

		var updated = new Storage.QueryItem { Id = item.Id, Title = "After" };
		cache.Store( [updated], Storage.WorkshopItemCache.OldestResponse( 0 ) );
		cache.Store( [item], stale );
		Assert.AreEqual( "After", cache.Find( item.Id ).Title );
	}

	/// <summary>
	/// The public item reads Steam's query payload and supplies the fields used by the menu.
	/// </summary>
	[TestMethod]
	public void ItemReadsWorkshopQueryDetails()
	{
		const string json = """
			{
				"Id": 123,
				"FileType": 2,
				"Preview": "https://example.com/preview.jpg",
				"Url": "https://example.com/content",
				"Previews": [
					{ "Type": 0, "Url": "first" },
					{ "Type": 1, "Url": "video" },
					{ "Type": 0, "Url": "" },
					{ "Type": 0, "Url": "second" }
				],
				"Metadata": "{\"Meta\":\"{\\\"MaxPlayers\\\":8}\"}",
				"NumSecondsPlayedDuringTimePeriod": 120
			}
			""";

		var item = System.Text.Json.JsonSerializer.Deserialize<Storage.QueryItem>( json );

		Assert.AreEqual( 2, (int)item.FileType );
		Assert.AreEqual( "https://example.com/preview.jpg", item.Thumbnail );
		Assert.AreEqual( "https://example.com/content", item.Url );
		Assert.AreEqual( "https://steamcommunity.com/sharedfiles/filedetails/?id=123", item.WorkshopUrl );
		CollectionAssert.AreEqual( new[] { "first", "second" }, item.Images.ToArray() );
		CollectionAssert.AreEqual( new[] { "video" }, item.YouTubeVideos.ToArray() );
		Assert.AreEqual( 8, item.GetMeta( "maxplayers", 0 ) );
		Assert.AreEqual( 120UL, item.SecondsPlayedLast30Days );
		Assert.AreEqual( 0UL, item.PlaytimeSessionsLast30Days );
	}

	/// <summary>
	/// Query results can be edited without changing a cached copy or reusing stale parsed metadata.
	/// </summary>
	[TestMethod]
	public void QueryItemEditsAreIndependent()
	{
		var item = new Storage.QueryItem
		{
			Title = "Original",
			Tags = ["map"],
			KeyValues = new() { ["package"] = "org.map" },
			Metadata = System.Text.Json.JsonSerializer.Serialize( new WorkshopItemMetaData { Meta = """{"Players":4}""" } )
		};

		Assert.AreEqual( 4, item.GetMeta<int>( "players" ) );

		var copy = item.Copy();
		copy.Title = "Edited";
		copy.Tags.Clear();
		copy.KeyValues.Clear();
		copy.Metadata = null;

		Assert.AreEqual( "Original", item.Title );
		Assert.AreEqual( "map", item.Tags.Single() );
		Assert.AreEqual( "org.map", item.PackageIdent );
		Assert.AreEqual( 0, copy.GetMeta<int>( "players" ) );
		Assert.AreEqual( 4, item.GetMeta<int>( "players" ) );
	}

	/// <summary>
	/// A main preview returned by handle alone counts as existing Workshop artwork during publishing.
	/// </summary>
	[TestMethod]
	public void PreviewHandleWithoutUrlCountsAsExistingArtwork()
	{
		var item = System.Text.Json.JsonSerializer.Deserialize<Storage.QueryItem>( """{"Id":123,"PreviewHandle":456}""" );

		Assert.AreEqual( "workshop://123/thumb", item.Thumbnail );
		Assert.IsTrue( item.HasImages );
	}

	/// <summary>
	/// Steam supplies addon identity; publisher-supplied package names and item IDs cannot redirect a download.
	/// </summary>
	[TestMethod]
	public void AddonLoadsFromWorkshopMetadataWithoutBackendIdentity()
	{
		var item = new Storage.QueryItem
		{
			Id = 1234,
			Title = "Rust props",
			Tags = ["addon"],
			KeyValues = new Dictionary<string, string> { ["package"] = "other.package" },
			Metadata = System.Text.Json.JsonSerializer.Serialize( new WorkshopItemMetaData
			{
				TypeName = "addon",
				PackageIdent = "other.package",
				Meta = "{\"WorkshopId\":999,\"ParentPackage\":\"org.game\"}",
				ApiVersion = 123
			} )
		};

		Assert.IsTrue( WorkshopAddons.IsAddonForGame( item, "org.game" ) );
		Assert.IsFalse( WorkshopAddons.IsAddonForGame( item, "org.other" ) );
	}

	/// <summary>
	/// Missing or invalid metadata cannot turn a Workshop item into a loadable addon.
	/// </summary>
	[TestMethod]
	[DataRow( null )]
	[DataRow( "bad json" )]
	[DataRow( "{}" )]
	[DataRow( "{\"TypeName\":\"game\"}" )]
	[DataRow( "{\"TypeName\":\"addon\",\"Meta\":\"[]\"}" )]
	[DataRow( "{\"TypeName\":\"addon\",\"Meta\":\"{\\\"ParentPackage\\\":123}\"}" )]
	public void InvalidAddonMetadataIsRejected( string metadata )
	{
		Assert.IsFalse( WorkshopAddons.IsAddonForGame( new Storage.QueryItem { Id = 1234, Tags = ["addon"], Metadata = metadata }, "org.game" ) );
	}

	/// <summary>
	/// An addon needs a real Steam ID and metadata targeting the current game.
	/// </summary>
	[TestMethod]
	[DataRow( "addon", 1234, "org.game", true )]
	[DataRow( "Addon", 1234, "ORG.GAME#42", true )]
	[DataRow( "addon", 1234, "https://sbox.game/org/game", true )]
	[DataRow( "game", 1234, "org.game", false )]
	[DataRow( "addon", 0, "org.game", false )]
	[DataRow( "addon", 1234, "org.other", false )]
	[DataRow( "addon", 1234, "other.game", false )]
	[DataRow( "addon", 1234, null, false )]
	[DataRow( null, 0, null, false )]
	public void AddonRequiresValidSteamIdAndTargetGame( string type, int workshopId, string parent, bool expected )
	{
		var item = new Storage.QueryItem
		{
			Id = (ulong)workshopId,
			Tags = ["addon"],
			Metadata = System.Text.Json.JsonSerializer.Serialize( new WorkshopItemMetaData
			{
				TypeName = type,
				Meta = System.Text.Json.JsonSerializer.Serialize( new { ParentPackage = parent } )
			} )
		};

		Assert.AreEqual( expected, WorkshopAddons.IsAddonForGame( item, "org.game" ) );
	}

	[TestMethod]
	[DataRow( "org.game", "org.other", true )]
	[DataRow( "ORG.BASE#42", "org.base", true )]
	[DataRow( "org.base", "org.other", false )]
	[DataRow( "org.base", "*", false )]
	[DataRow( "org.base", "org.*", false )]
	[DataRow( "org.*", "org.*", false )]
	[DataRow( "org.base", null, false )]
	public void AddonMountRequiresExplicitCompatibleTarget( string parent, string compatible, bool expected )
	{
		var metadata = new WorkshopItemMetaData
		{
			TypeName = "addon",
			Meta = System.Text.Json.JsonSerializer.Serialize( new { ParentPackage = parent } )
		};

		Assert.AreEqual( expected, WorkshopAddons.IsAddonMetadataForGame( metadata, "org.game", [compatible] ) );
	}

	[TestMethod]
	public void InheritedAddonCannotClaimTheGamesDefaultWithAnExtraTag()
	{
		var metadata = new WorkshopItemMetaData { TypeName = "addon", Meta = "{\"ParentPackage\":\"org.base\"}" };
		var item = new Storage.QueryItem { Id = 1234, Tags = ["addon", "target_ident:org.base"] };
		Assert.IsTrue( WorkshopAddons.IsAddonMetadataForGame( metadata, "org.game", ["org.base"], item ) );
		item.Tags.Add( "target_ident:org.game" );
		Assert.IsFalse( WorkshopAddons.IsAddonMetadataForGame( metadata, "org.game", ["org.base"], item ) );
	}

	/// <summary>
	/// A Workshop mount exposes assets and code archives, but not publisher metadata or executable files.
	/// </summary>
	[TestMethod]
	[DataRow( "models/prop.vmdl_c", true )]
	[DataRow( "scripts/example.csx", true )]
	[DataRow( "metadata.json", false )]
	[DataRow( ".bin/package.cll", true )]
	[DataRow( "plugin.dll", false )]
	[DataRow( "plugin.dll ", false )]
	[DataRow( "../outside.txt", false )]
	public void WorkshopMountFiltersFiles( string path, bool expected )
	{
		Assert.AreEqual( expected, WorkshopFileSystem.IsContentFile( path ) );
	}

	/// <summary>
	/// The publishing wizard sends addons and games to Steam while retaining the standalone exclusion.
	/// </summary>
	[TestMethod]
	[DataRow( "addon", false, true )]
	[DataRow( "game", false, true )]
	[DataRow( "addon", true, false )]
	[DataRow( "game", true, false )]
	public void ProjectUsesExpectedPublisher( string type, bool standaloneOnly, bool workshop )
	{
		var project = new Project( (string)null )
		{
			Config = new() { Type = type, IsStandaloneOnly = standaloneOnly }
		};

		Assert.AreEqual( workshop, Editor.ProjectPublisher.PublishesToWorkshop( project ) );
	}

	[TestMethod]
	public void ClothingWorkshopIdDoesNotInstallFromWorkshop()
	{
		// A clothing package's Workshop item is only a stub for its steam inventory item - its files are on the backend
		var clothing = new RemotePackage { TypeName = "clothing", Version = new PackageRevision { Meta = "{\"WorkshopId\":1234}" } };

		Assert.AreEqual( 1234UL, clothing.WorkshopId );
		Assert.IsFalse( clothing.InstallsFromWorkshop );
	}

	/// <summary>
	/// Remote map packages cannot be mounted or installed, including packages that advertise a Workshop ID.
	/// </summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1234 )]
	public async System.Threading.Tasks.Task MapPackageCannotInstall( int workshopId )
	{
		var map = new RemotePackage
		{
			Org = new Package.Organization { Ident = "test" },
			Ident = "remote-map",
			TypeName = "map",
			Version = new PackageRevision { Meta = Json.Serialize( new { WorkshopId = workshopId } ) }
		};

		Assert.IsFalse( map.InstallsFromWorkshop );
		Assert.IsNull( await map.MountAsync() );
		await Assert.ThrowsExceptionAsync<System.InvalidOperationException>( () => PackageManager.InstallAsync(
			new PackageLoadOptions { Package = map, PackageIdent = map.FullIdent } ) );
	}

	[TestMethod]
	public void GameWithWorkshopIdInstallsFromWorkshop()
	{
		var game = new RemotePackage { TypeName = "game", Version = new PackageRevision { Meta = "{\"WorkshopId\":1234}" } };

		Assert.IsTrue( game.InstallsFromWorkshop );
	}

	/// <summary>
	/// Backend services know the running game by its Workshop ID. A game without one gets no services.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void GameIdIsRunningGameWorkshopId()
	{
		static RemotePackage Game( string meta ) => new()
		{
			Org = new Package.Organization { Ident = "test" },
			Ident = "game",
			TypeName = "game",
			Version = new PackageRevision { Meta = meta }
		};

		try
		{
			Assert.AreEqual( 0UL, Application.GameId );

			Application.GamePackage = Game( "{\"WorkshopId\":1234}" );
			Assert.AreEqual( 1234UL, Application.GameId );

			Application.GamePackage = Game( "{}" );
			Assert.AreEqual( 0UL, Application.GameId );
		}
		finally
		{
			Application.GamePackage = null;
		}
	}

	/// <summary>
	/// Published addons use Steam for their content, including when the package type uses different casing.
	/// </summary>
	[TestMethod]
	[DataRow( "addon" )]
	[DataRow( "Addon" )]
	public void AddonWithWorkshopIdInstallsFromWorkshop( string type )
	{
		var addon = new RemotePackage { TypeName = type, Version = new PackageRevision { Meta = "{\"WorkshopId\":1234}" } };

		Assert.IsTrue( addon.InstallsFromWorkshop );
	}

	/// <summary>
	/// Packages published before the Workshop migration still use backend downloads.
	/// </summary>
	[TestMethod]
	[DataRow( "game" )]
	[DataRow( "addon" )]
	public void PackageWithoutWorkshopIdDownloadsFromBackend( string type )
	{
		var package = new RemotePackage { TypeName = type, Version = new PackageRevision { Meta = "{}" } };

		Assert.IsFalse( package.InstallsFromWorkshop );
	}

	/// <summary>
	/// Searched packages have no revision, so their size comes from the listing (issue #3955). Once a revision
	/// is known, its total size takes precedence. The listing is synthetic, following the backend contract.
	/// </summary>
	[TestMethod]
	public void SearchListingFileSizeUsedUntilRevisionLoads()
	{
		const string json = """
			{
				"Packages": [
					{
						"Org": { "Ident": "issue3955", "Title": "Issue 3955" },
						"Ident": "small-map",
						"Title": "Small Map",
						"TypeName": "map",
						"FileSize": 2097152
					}
				],
				"TotalCount": 1
			}
			""";

		try
		{
			var listing = System.Text.Json.JsonSerializer.Deserialize<Sandbox.Services.PackageFindResult>( json, Sandbox.Services.ServiceJsonContext.WithFallback );
			var package = (RemotePackage)Package.FindResult.FromDto( listing ).Packages.Single();

			Assert.IsNull( package.Revision );
			Assert.AreEqual( 2.0f, package.FileSize, 0.0001f );

			package.Version = new PackageRevision { TotalSize = 5 * 1024 * 1024 };
			Assert.AreEqual( 5.0f, package.FileSize, 0.0001f );
		}
		finally
		{
			// Mapping a search result also puts it in the shared package cache
			Package.ClearCache( "issue3955.small-map" );
		}
	}
}
