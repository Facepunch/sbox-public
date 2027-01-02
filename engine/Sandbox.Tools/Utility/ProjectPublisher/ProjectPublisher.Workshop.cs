using Sandbox.DataModel;
using System;
using System.IO;
using System.Threading;

namespace Editor;

public partial class ProjectPublisher
{
	/// <summary>
	/// The package type whose files go in a workshop item rather than on the backend ("map", "clothing", "game" or
	/// "addon"), or null if this isn't one of those. It's the item's tag on the Workshop.
	/// </summary>
	string WorkshopType;

	/// <summary>
	/// The map or clothing asset being published to a workshop item, which remembers the item's id. Null for a game or addon.
	/// </summary>
	Asset WorkshopAsset;

	/// <summary>
	/// The files that go in the workshop item (<see cref="GoesInWorkshop"/>). The backend only gets what <see cref="StaysOnBackend"/>.
	/// </summary>
	public WorkshopContent WorkshopFiles { get; private set; }

	string WorkshopTitleOverride;

	internal delegate Task<ulong> SubmitWorkshopItem( ulong id, string folder, bool microtransaction, Action<Storage.Publisher> configure, string note );
	internal SubmitWorkshopItem WorkshopSubmit { get; set; } = WorkshopUtils.Upload;

	/// <summary>
	/// Supplies the edited addon details for preparation without saving the project on preview.
	/// </summary>
	public void SetWorkshopDetails( string title, string addonType )
	{
		WorkshopTitleOverride = title;
		if ( addonType is null ) Meta.Remove( AddonTypeMetaKey );
		else SetMeta( AddonTypeMetaKey, addonType );
	}

	/// <summary>
	/// The item's Steam metadata - what a query of the workshop says it is, before it's downloaded, and what
	/// identifies it once it's installed
	/// </summary>
	string WorkshopMetadata;

	/// <summary>
	/// The workshop item the files go in, or 0 to create one
	/// </summary>
	ulong WorkshopItemId;

	bool WorkshopItemChecked;

	/// <summary>
	/// Does the workshop item's page have images already? Then they're the creator's to look after on Steam,
	/// and publishing doesn't add any.
	/// </summary>
	bool WorkshopHasImages;

	/// <summary>
	/// Does the workshop item have a main thumbnail? Then it keeps it, unless one's picked for this publish.
	/// </summary>
	bool WorkshopHasThumb;

	/// <summary>
	/// Something whoever's publishing should know about the workshop item first, like that it isn't
	/// theirs. Null if there's nothing to say.
	/// </summary>
	public string WorkshopWarning { get; private set; }

	/// <summary>
	/// Do this asset's files go in a workshop item?
	/// </summary>
	static bool IsWorkshopAsset( Asset asset )
	{
		return asset.Publishing.PackageType() is "map" or "clothing";
	}

	/// <summary>
	/// The package type whose files publishing this project puts in a workshop item - "map" or "clothing" for those
	/// assets, "game" for a game, "addon" for an addon - or null if they go on the backend
	/// </summary>
	static string WorkshopTypeFor( Project project )
	{
		if ( project.ProjectSourceObject is Asset asset )
			return IsWorkshopAsset( asset ) ? asset.Publishing.PackageType() : null;

		return project.Config.Type is "game" or "addon" or "map" or "clothing" && !project.Config.IsStandaloneOnly
			? project.Config.Type
			: null;
	}

	/// <summary>
	/// The workshop item the files go in, or 0 if there isn't one yet. Its ID is kept from the last upload
	/// (<see cref="SavedWorkshopItemId"/>). Without one - last published before it was kept, or from another
	/// machine - the backend's package says which item it is.
	/// </summary>
	static ulong FindWorkshopItemId( Project project, Package published, Asset asset )
	{
		if ( SavedWorkshopItemId( project, asset ) is var saved and not 0 )
			return saved;

		return published is { InstallsFromWorkshop: true } ? published.WorkshopId : 0;
	}

	/// <summary>
	/// The workshop item ID kept from the last upload, or 0 - in <paramref name="asset"/>'s metadata for a map,
	/// which has no project file of its own, and in the project for a game or addon
	/// </summary>
	static ulong SavedWorkshopItemId( Project project, Asset asset )
	{
		return asset is not null ? asset.MetaData.Get( "WorkshopId", 0UL ) : project.Config.GetMetaOrDefault( "WorkshopId", 0UL );
	}

	/// <summary>
	/// The workshop item ID kept from this project's last upload, or 0: a map's from its asset, anything else's from the project
	/// </summary>
	public static ulong GetSavedWorkshopItemId( Project project ) => SavedWorkshopItemId( project, project.ProjectSourceObject as Asset );

	/// <summary>
	/// The project's package as it's published on the backend, or null if it never has been. Not
	/// <see cref="Package.FetchAsync(string, bool)"/>, which gives back the project's own local package.
	/// </summary>
	public static Task<Package> FetchPublishedPackageAsync( Project project ) => Package.FetchPublishedAsync( project.Config.FullIdent );

	/// <summary>
	/// The workshop item a publish of this project goes to unless it's told otherwise - 0 if it isn't a map,
	/// game or addon, or it'll make a new item
	/// </summary>
	public static async Task<ulong> GetWorkshopItemIdAsync( Project project )
	{
		if ( WorkshopTypeFor( project ) is null )
			return 0;

		var asset = project.ProjectSourceObject as Asset;
		var saved = SavedWorkshopItemId( project, asset );

		// Kept already, so there's no need to ask - and an addon's not on the backend to ask about
		if ( saved != 0 || PublishesOnlyToWorkshop( project ) )
			return saved;

		return FindWorkshopItemId( project, await FetchPublishedPackageAsync( project ), asset );
	}

	/// <summary>
	/// What a workshop item is, for checking it's the right one before publishing to it
	/// </summary>
	/// <param name="Title">Its title, or null if Steam couldn't find it</param>
	/// <param name="Thumb">Its main thumbnail, or null if it hasn't got one</param>
	/// <param name="Warning">Why publishing to it might not work, or null if it looks fine</param>
	/// <param name="Updated">When it was last updated, or default if Steam couldn't find it</param>
	/// <param name="Subscriptions">How many people are subscribed to it</param>
	/// <param name="Size">How big its files are, in bytes</param>
	/// <param name="Url">Its page on the Steam Workshop</param>
	/// <param name="Visibility">Who can see it on the Workshop, or null if Steam couldn't find it</param>
	public record WorkshopItemInfo( string Title, string Thumb, string Warning, DateTimeOffset Updated, long Subscriptions, long Size, string Url, Storage.Visibility? Visibility )
	{
		/// <summary>
		/// The description currently displayed on Steam.
		/// </summary>
		public string Description { get; init; }

		/// <summary>
		/// Existing tags to preserve when adding the asset pack tag.
		/// </summary>
		public IReadOnlyList<string> Tags { get; init; }
	}

	/// <summary>
	/// Ask Steam about a workshop item - not from its cache, it might have just been published
	/// </summary>
	public static async Task<WorkshopItemInfo> GetWorkshopItemInfoAsync( ulong id )
	{
		var item = await FetchWorkshopItem( id, 0 );

		return new WorkshopItemInfo( item?.Title, string.IsNullOrEmpty( item?.PreviewUrl ) ? null : item.PreviewUrl, WarningFor( id, item ),
			item?.Updated ?? default, item?.Subscriptions ?? 0, (long)(item?.Size ?? 0), Storage.GetWorkshopUrl( id ), (Storage.Visibility?)item?.Visibility )
		{ Description = item?.Description, Tags = item?.Tags };
	}

	/// <summary>
	/// A workshop item the files could go in
	/// </summary>
	/// <param name="Id">Its Workshop id</param>
	/// <param name="Title">Its title on the Workshop</param>
	/// <param name="Thumb">Its main thumbnail, or null if it hasn't got one</param>
	public record PublishedWorkshopItem( ulong Id, string Title, string Thumb = null );

	/// <summary>
	/// The workshop items we've published of this type (e.g. "map" or "game"), newest first. Empty if Steam couldn't be asked.
	/// </summary>
	public static async Task<PublishedWorkshopItem[]> GetPublishedWorkshopItemsAsync( string type )
	{
		try
		{
			var result = await new Storage.Query { Author = Game.SteamId, TagsRequired = { type } }.RunAll();

			return result.Items.Select( x => new PublishedWorkshopItem( x.Id, x.Title, string.IsNullOrEmpty( x.PreviewUrl ) ? null : x.PreviewUrl ) ).ToArray();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't list our published {type} workshop items ({e.Message})" );
			return [];
		}
	}

	static async Task<Storage.QueryItem> FetchWorkshopItem( ulong id, int maxCacheAge )
	{
		try
		{
			return await Storage.GetItemAsync( id, maxCacheAge: maxCacheAge );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't look up workshop item {id} ({e.Message})" );
			return null;
		}
	}

	/// <summary>
	/// Why publishing to this item might not work, or null. Someone else's item can still be published to by its
	/// contributors, so that's worth checking rather than a dead end.
	/// </summary>
	internal static string WarningFor( ulong id, Storage.QueryItem item )
	{
		if ( item?.Owner is null || item.Owner.Id == 0 )
			return $"Couldn't find workshop item {id}. If it's been deleted or hidden, Steam won't accept the upload.";

		if ( item.Owner.Id != Game.SteamId )
			return $"Workshop item {id} belongs to {item.OwnerName ?? item.Owner.Id.ToString()}. Steam will only accept the upload if you're one of its contributors.";

		return null;
	}

	/// <summary>
	/// The item <see cref="SetWorkshopItem"/> chose, if it was called
	/// </summary>
	ulong ChosenWorkshopItemId;
	bool WorkshopItemChosen;

	/// <summary>
	/// Put the files in this workshop item, or a new one with 0, rather than the one the package says. Before
	/// <see cref="PrePublish"/>.
	/// </summary>
	public void SetWorkshopItem( ulong id )
	{
		ChosenWorkshopItemId = id;
		WorkshopItemChosen = true;
	}

	/// <summary>
	/// Who can see the workshop item, as <see cref="SetWorkshopVisibility"/> set it - null leaves an existing item as
	/// it is, and makes a new one <see cref="Storage.Visibility.Unlisted"/>
	/// </summary>
	Storage.Visibility? WorkshopVisibility;

	/// <summary>
	/// Who can see the workshop item once it's published. Before <see cref="Publish"/>.
	/// </summary>
	public void SetWorkshopVisibility( Storage.Visibility visibility )
	{
		WorkshopVisibility = visibility;
	}

	/// <summary>
	/// Find the workshop item the files go in, and check it looks like we can publish to it
	/// </summary>
	async Task CheckWorkshopItem()
	{
		if ( WorkshopType is null || WorkshopItemChecked )
			return;

		WorkshopItemChecked = true;

		var current = IsWorkshopOnly ? null : await FetchPublishedPackageAsync( Project );
		BackendPackage = current;
		WorkshopItemId = WorkshopItemChosen ? ChosenWorkshopItemId
			: FindWorkshopItemId( Project, current, WorkshopAsset );

		// First publish, we'll create one
		if ( WorkshopItemId == 0 )
			return;

		// Never make a new item if we can't find it, it might just be hidden from us - that would split the package in two
		var item = await FetchWorkshopItem( WorkshopItemId, 0 );
		WorkshopWarning = WarningFor( WorkshopItemId, item );

		if ( WorkshopWarning is not null )
			Log.Warning( WorkshopWarning );

		// If we can't see it we can't tell - leave its images alone
		WorkshopHasImages = item?.HasImages ?? true;
		WorkshopHasThumb = item is null || item.Thumbnail is not null;
	}

	/// <summary>
	/// The package's thumb, which the workshop item's main thumbnail is made from - kept here, it isn't one of the item's files
	/// </summary>
	ProjectFile WorkshopThumb;

	/// <summary>
	/// Does this file stay on the backend? A map's thumbnail does, for the package's thumb - a game's art on the
	/// backend is set on its page, so it isn't replaced. The code (<c>.bin/</c>) does too - the backend compiles it,
	/// so players don't have to.
	/// </summary>
	bool StaysOnBackend( ProjectFile file )
	{
		if ( IsWorkshopOnly )
			return false;

		if ( file == WorkshopThumb )
			return WorkshopAsset is not null;

		return IsCode( file );
	}

	/// <summary>
	/// Does this file go in the workshop item? Everything but the thumb, and of the code only the code archives
	/// (<c>.cll</c>), so the item has everything playing it needs. Never a <c>.server.cll</c> - the item's public, and
	/// that's the server's own code. Clothing only gets compiled files - no scripts, sources or thumbnails.
	/// </summary>
	bool GoesInWorkshop( ProjectFile file )
	{
		if ( file == WorkshopThumb )
			return false;

		if ( WorkshopType == "clothing" )
			return file.Name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase );

		if ( !IsCode( file ) )
			return true;

		return file.Name.EndsWith( ".cll", StringComparison.OrdinalIgnoreCase )
			&& !file.Name.EndsWith( ".server.cll", StringComparison.OrdinalIgnoreCase );
	}

	static bool IsCode( ProjectFile file ) => file.Name.StartsWith( ".bin/", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Move the files that go in the workshop item out of the manifest, leaving what <see cref="StaysOnBackend"/>
	/// </summary>
	void MoveFilesToWorkshop()
	{
		if ( WorkshopType is null || WorkshopFiles is not null )
			return;

		WorkshopThumb = Manifest.FindAsset( ThumbnailPath );

		WorkshopMetadata = BuildWorkshopMetadata();

		var content = new WorkshopContent();
		foreach ( var file in Manifest.Assets.Where( GoesInWorkshop ) )
		{
			var path = file.Name.TrimStart( '/' );
			if ( !path.Equals( WorkshopItemMetaData.FileName, StringComparison.OrdinalIgnoreCase ) )
				content.Add( path, file.AbsolutePath, file.Contents );
		}

		content.Add( WorkshopItemMetaData.FileName, null, System.Text.Encoding.UTF8.GetBytes( SerializeWorkshopMetadata( Meta ) ) );
		WorkshopFiles = content;
		Manifest.Assets.RemoveAll( x => !StaysOnBackend( x ) );
	}

	/// <summary>
	/// The keys of the package's meta that the workshop item's Steam metadata carries, most important first - only
	/// what's needed before it's downloaded, Steam's metadata is small. All of it's in the item's
	/// <see cref="WorkshopItemMetaData.FileName"/>. The id and that it installs from the workshop are known from the item itself.
	/// </summary>
	static readonly Dictionary<string, string[]> WorkshopMetaKeys = new()
	{
		["map"] = ["PrimaryAsset", "ParentPackage"],
		["clothing"] = ["PrimaryAsset"],
		["addon"] = ["ParentPackage"],
		["game"] = ["LaunchMode", "MaxPlayers", "MinPlayers", "RecommendedMinPlayers", "RecommendedMaxPlayers", "ControlModes", "UsesStreamerFeatures", "AllowAddons", "ShowAvatar", "AddonTypes", "MapSettings"],
	};

	/// <summary>
	/// The project meta key the tags picked for its workshop item are kept under
	/// </summary>
	public const string WorkshopTagsMetaKey = "WorkshopTags";

	/// <summary>
	/// The tag on clothing items uploaded as compiled files only
	/// </summary>
	public const string CompiledTag = "compiled";

	/// <summary>
	/// The tags that can be picked for a workshop item of this type ("map" or "game"). Keep them the same as the
	/// Workshop tags on Steamworks, so Steam's own filters match.
	/// </summary>
	/// <remarks>
	/// From the tags sbox.game packages use most, with the near-duplicates folded together (rp, clicker, roguelite...).
	/// How a game's played and how many it's for aren't here, they come from its player settings.
	/// </remarks>
	public static string[] WorkshopTagChoices( string type ) => type switch
	{
		"game" => Storage.GameTags.ToArray(),
		"map" => ["Arena", "City", "Deathmatch", "Horror", "Indoor", "Large", "Liminal", "Nature", "Racing", "Remake", "Roleplay", "Sandbox", "Scenic", "Small", "Space"],
		_ => []
	};

	/// <summary>
	/// The meta key of a game's addon types (<see cref="PackageInfo.AddonTypes"/>)
	/// </summary>
	public const string AddonTypesMetaKey = "AddonTypes";

	/// <summary>
	/// The meta key of the one of its game's addon types an addon's picked - what it is, like a category
	/// </summary>
	public const string AddonTypeMetaKey = "AddonType";

	/// <summary>
	/// The most tags that can be picked for an item - enough to say what it is, and it keeps room for the ones a
	/// game gets from its player settings (Steam takes 32 at most)
	/// </summary>
	public const int MaxPickedWorkshopTags = 5;

	/// <summary>
	/// The player settings that go on a game's item as key values - how many it's for isn't a tag, it's these
	/// </summary>
	static readonly string[] PlayerKeyValues = ["MinPlayers", "MaxPlayers", "RecommendedMinPlayers", "RecommendedMaxPlayers"];

	/// <summary>
	/// The workshop item's tags - its type, the ones picked, an addon's target game and the one of that game's addon types it is, and a game's player settings
	/// </summary>
	async Task<IEnumerable<string>> BuildWorkshopTags()
	{
		var tags = new List<string> { WorkshopType };
		var choices = WorkshopTagChoices( WorkshopType );

		// Marks clothing uploaded as compiled files only, so it can be told apart from older uploads
		if ( WorkshopType == "clothing" )
			tags.Add( CompiledTag );

		// Make the target searchable without fetching each item's metadata.
		if ( WorkshopType == "addon" && Package.TryParseIdentParts( Project.Config.GetMetaOrDefault<string>( "ParentPackage", null ), out var target ) )
		{
			var ident = $"{target.org}.{target.package}".ToLowerInvariant();
			tags.Add( $"target_ident:{ident}" );

			var targetPackage = await Package.FetchAsync( ident, false, false )
				?? throw new InvalidOperationException( $"Couldn't resolve target game '{ident}' for the Workshop upload." );

			// What it is, of the types its game offers - one that's been dropped since it was picked doesn't go up
			var addonType = Project.Config.GetMetaOrDefault<string>( AddonTypeMetaKey, null );
			if ( targetPackage.Info.AddonTypes.Contains( addonType ) )
				tags.Add( addonType );

			if ( targetPackage.InstallsFromWorkshop )
			{
				tags.Add( $"target:{targetPackage.WorkshopId}" );
			}
		}

		// Only ones we offer - one that's been dropped since it was picked doesn't go up
		tags.AddRange( Project.Config.GetMetaOrDefault( WorkshopTagsMetaKey, Array.Empty<string>() ).Where( choices.Contains ).Take( MaxPickedWorkshopTags ) );

		if ( WorkshopType == "game" )
			tags.AddRange( PlayerTags( Project.Config ) );

		return tags.Distinct();
	}

	/// <summary>
	/// The tags a game's workshop item gets for how it's played - singleplayer, multiplayer, co-op and versus - made
	/// from its player settings rather than picked
	/// </summary>
	public static List<string> PlayerTags( ProjectConfig config )
	{
		var tags = new List<string>();

		// Defaults as the player settings show them
		var min = config.GetMetaOrDefault( "MinPlayers", 1 );
		var max = config.GetMetaOrDefault( "MaxPlayers", 16 );
		var recommendedMin = config.GetMetaOrDefault( "RecommendedMinPlayers", 0 );
		var recommendedMax = config.GetMetaOrDefault( "RecommendedMaxPlayers", 0 );
		var coop = config.GetMetaOrDefault( "Coop", false );
		var versus = config.GetMetaOrDefault( "Versus", false );

		// What it's meant for, or failing that what a lobby of it holds - no recommended max is as many as it holds
		var from = Math.Max( recommendedMin > 0 ? recommendedMin : min, 1 );
		var to = Math.Max( recommendedMax > 0 ? recommendedMax : max, from );

		if ( from <= 1 ) tags.Add( "Singleplayer" );
		if ( to > 1 || coop || versus ) tags.Add( "Multiplayer" );
		if ( coop ) tags.Add( "Co-op" );
		if ( versus ) tags.Add( "Versus" );

		return tags;
	}

	/// <summary>
	/// Steam won't take an item's metadata this long or longer (k_cchDeveloperMetadataMax)
	/// </summary>
	const int MaxMetadataLength = 5000;

	/// <summary>
	/// The workshop item's Steam metadata, with as many of <see cref="WorkshopMetaKeys"/> as fit
	/// </summary>
	string BuildWorkshopMetadata()
	{
		var meta = new Dictionary<string, object>();
		var metadata = SerializeWorkshopMetadata( meta );

		foreach ( var key in WorkshopMetaKeys.GetValueOrDefault( WorkshopType, [] ) )
		{
			if ( !Meta.TryGetValue( key, out var value ) || value is null )
				continue;

			meta[key] = value;
			var withKey = SerializeWorkshopMetadata( meta );

			if ( System.Text.Encoding.UTF8.GetByteCount( withKey ) >= MaxMetadataLength )
			{
				Log.Warning( $"{key} doesn't fit in the workshop item's metadata, so it's left out" );
				meta.Remove( key );
				continue;
			}

			metadata = withKey;
		}

		return metadata;
	}

	string SerializeWorkshopMetadata( Dictionary<string, object> meta ) => Json.Serialize( new WorkshopItemMetaData
	{
		PackageIdent = IsWorkshopOnly ? null : Project.Config.FullIdent,
		Title = WorkshopTitleOverride ?? Project.Config.Title,
		TypeName = WorkshopType,
		Meta = Json.Serialize( meta ),
		ApiVersion = Sandbox.Engine.Protocol.Api
	} );

	enum WorkshopStage
	{
		None,
		Copying,
		Media,
		Submitting,
		Done
	}

	WorkshopStage workshopStage;
	Storage.Publisher workshopItem;
	long workshopBytesCopied;

	/// <summary>
	/// Does this publish put its files in a Steam Workshop item?
	/// </summary>
	public bool HasWorkshopUpload => WorkshopType is not null;

	/// <summary>
	/// Would publishing this project put its files in a Steam Workshop item?
	/// </summary>
	public static bool PublishesToWorkshop( Project project ) => WorkshopTypeFor( project ) is not null;

	/// <summary>
	/// Addons, maps and clothing are identified and published entirely through Steam Workshop, without a backend package.
	/// </summary>
	public static bool PublishesOnlyToWorkshop( Project project ) => project.Config.Type is "addon" or "map" or "clothing";

	/// <summary>
	/// The workshop item this publishes to, or 0 if it'll create a new one
	/// </summary>
	public ulong WorkshopTargetItemId => WorkshopItemId;

	/// <summary>
	/// The workshop item's page on Steam, once there is one
	/// </summary>
	public string WorkshopUrl => HasWorkshopUpload && WorkshopItemId != 0 ? Storage.GetWorkshopUrl( WorkshopItemId ) : null;

	/// <summary>
	/// How many files go in the workshop item
	/// </summary>
	public int WorkshopFileCount => WorkshopFiles?.Files.Count ?? 0;

	/// <summary>
	/// The size of the files that go in the workshop item, in bytes
	/// </summary>
	public long WorkshopUploadSize => WorkshopFiles?.Size ?? 0;

	/// <summary>
	/// Have the files gone up to the workshop? A retried publish doesn't upload them again.
	/// </summary>
	public bool IsWorkshopUploaded => workshopStage == WorkshopStage.Done;

	/// <summary>
	/// What the workshop upload is doing right now, or null if it hasn't started
	/// </summary>
	public string WorkshopUploadStatus => workshopStage switch
	{
		WorkshopStage.Copying => "Getting the files ready",
		WorkshopStage.Media => "Getting the images",
		WorkshopStage.Submitting => workshopItem?.Status switch
		{
			Storage.Publisher.UpdateStatus.PreparingConfig => "Preparing",
			Storage.Publisher.UpdateStatus.PreparingContent => "Steam is preparing the files",
			Storage.Publisher.UpdateStatus.UploadingContent => "Uploading to Steam",
			Storage.Publisher.UpdateStatus.UploadingPreviewFile => "Uploading the preview image",
			Storage.Publisher.UpdateStatus.CommittingChanges => "Finishing up",
			_ => "Waiting for Steam"
		},
		WorkshopStage.Done => "Uploaded",
		_ => null
	};

	/// <summary>
	/// How far through the current stage of the workshop upload we are, in bytes
	/// </summary>
	public long WorkshopBytesDone => workshopStage == WorkshopStage.Submitting ? (long)(workshopItem?.BytesProcessed ?? 0) : workshopBytesCopied;

	/// <summary>
	/// The size of the current stage of the workshop upload, in bytes. Steam doesn't know until it's started.
	/// </summary>
	public long WorkshopBytesTotal => workshopStage == WorkshopStage.Submitting ? (long)(workshopItem?.BytesTotal ?? 0) : WorkshopUploadSize;

	/// <summary>
	/// Completed fraction of the current stage, using Steam's progress during submission.
	/// </summary>
	public float? WorkshopProgress => workshopStage switch
	{
		WorkshopStage.Copying when WorkshopUploadSize > 0 => (float)workshopBytesCopied / WorkshopUploadSize,
		WorkshopStage.Submitting => workshopItem?.UploadFraction,
		WorkshopStage.Done => 1,
		_ => null
	};

	/// <summary>
	/// Upload the workshop item's files, and publish the item's id with the revision.
	/// Throws if it fails, the revision would point at files that aren't there.
	/// </summary>
	async Task PublishToWorkshop( CancellationToken cancel )
	{
		if ( WorkshopType is null || IsWorkshopUploaded )
			return;

		if ( WorkshopFiles is null )
			throw new InvalidOperationException( "Call PrePublish before Publish" );

		var uploadName = Guid.NewGuid().ToString( "N" );
		var folderName = $"workshop/{uploadName}";
		var previewName = $"workshop/{uploadName}.jpg";
		var mediaFolderName = $"workshop/{uploadName}.media";

		FileSystem.ProjectTemporary.CreateDirectory( folderName );

		var folder = FileSystem.ProjectTemporary.GetFullPath( folderName );

		try
		{
			workshopStage = WorkshopStage.Copying;
			workshopBytesCopied = 0;

			await WorkshopFiles.StageAsync( folder, cancel, bytes => workshopBytesCopied += bytes );

			workshopStage = WorkshopStage.Media;

			// The main thumbnail is the one checked before publishing - one picked for this publish, otherwise the
			// one the item has. An item without one gets the package's thumb on sbox.game, otherwise the one we rendered.
			// Square, as Steam shows them.
			var thumb = FitPreviewImage( WorkshopThumb?.Contents, true );
			var previewBytes = ThumbnailChosen ? thumb
				: WorkshopHasThumb ? null
				: await DownloadPreviewImage( BackendPackage?.Thumb, cancel, true ) ?? thumb;

			// Only an item with no images gets the screenshots - otherwise they're the creator's on Steam
			var media = WorkshopHasImages ? new List<string>() : await DownloadMedia( mediaFolderName, cancel );

			string preview = null;

			if ( previewBytes is not null )
			{
				FileSystem.ProjectTemporary.WriteAllBytes( previewName, previewBytes );
				preview = FileSystem.ProjectTemporary.GetFullPath( previewName );
			}

			var tags = await BuildWorkshopTags();
			cancel.ThrowIfCancellationRequested();

			workshopStage = WorkshopStage.Submitting;

			var isNewItem = WorkshopItemId == 0;

			// Clothing is sold as Steam inventory items, which need a microtransaction item
			var itemId = await WorkshopSubmit( WorkshopItemId, folder, WorkshopType == "clothing", item =>
			{
				workshopItem = item;

				item.SetTitle( Project.Config.Title );
				item.SetMetaData( WorkshopMetadata );
				// Steam replaces all of the item's tags with these
				foreach ( var tag in tags )
					item.SetTag( tag );

				if ( IsWorkshopOnly )
				{
					item.RemoveKeyValues( "package" );
				}
				else
				{
					item.SetKeyValue( "package", Project.Config.FullIdent );
				}

				// Key values add to what's there - take the old ones off first
				if ( WorkshopType == "game" )
				{
					foreach ( var key in PlayerKeyValues )
					{
						item.RemoveKeyValues( key );

						if ( Project.Config.GetMetaOrDefault( key, 0 ) is > 0 and var value )
							item.SetKeyValue( key, value.ToString() );
					}

					// Whether it has a menu of its own - the platform menu reads it before the game's downloaded, and
					// doesn't load a game that hasn't
					item.RemoveKeyValues( "MenuScene" );

					if ( Project.Config.GetMetaOrDefault( "MenuScene", "" ) is { Length: > 0 } menuScene )
						item.SetKeyValue( "MenuScene", menuScene );
				}

				// A new item isn't for everyone until whoever's publishing says so
				if ( WorkshopVisibility is { } visibility )
					item.SetVisibility( visibility );
				else if ( isNewItem )
					item.SetVisibility( Storage.Visibility.Unlisted );

				if ( preview is not null )
					item.SetPreviewImage( preview );

				// A new item gets its sbox.game summary - after that the description's the creator's own
				if ( isNewItem && !string.IsNullOrWhiteSpace( BackendPackage?.Summary ) )
					item.SetDescription( BackendPackage.Summary );

				foreach ( var image in media )
					item.AddPreviewImage( image );

			}, WorkshopChangeNote() );

			CompleteWorkshopUpload( itemId );

			SetMeta( "WorkshopId", itemId );
			workshopStage = WorkshopStage.Done;

			if ( WorkshopUtils.NeedsLegalAgreement() )
			{
				PromptLegalAgreement( itemId );
			}
		}
		catch
		{
			workshopStage = WorkshopStage.None;
			throw;
		}
		finally
		{
			workshopItem = null;
			WorkshopUtils.DeleteTemporaryFolder( folderName );

			if ( FileSystem.ProjectTemporary.FileExists( previewName ) )
				FileSystem.ProjectTemporary.DeleteFile( previewName );

			WorkshopUtils.DeleteTemporaryFolder( mediaFolderName );
		}
	}

	/// <summary>
	/// Remembers the Workshop item ID after a successful upload.
	/// </summary>
	internal void CompleteWorkshopUpload( ulong itemId )
	{
		if ( itemId == 0 )
			throw new Exception( WorkshopItemId != 0
				? $"Steam didn't accept the upload to workshop item {WorkshopItemId}. Only its owner and contributors can publish to it."
				: $"Couldn't create a workshop item for {Project.Config.Title}." );

		WorkshopItemId = itemId;

		// Kept for the next publish - a map or clothing's in its asset's metadata, a game or addon's in its project
		if ( WorkshopAsset is not null )
		{
			WorkshopAsset.MetaData.Set( "WorkshopId", itemId );
			return;
		}

		Project.Config.SetMeta( "WorkshopId", itemId );
		Project.Save();
	}

	/// <summary>
	/// The revision's change details, as the item's change note on Steam
	/// </summary>
	string WorkshopChangeNote()
	{
		if ( string.IsNullOrWhiteSpace( Manifest.Description ) )
			return Manifest.Summary ?? "";

		return $"{Manifest.Summary}\n\n{Manifest.Description}";
	}

	/// <summary>
	/// The package as it is on the backend before this publish - where its art, screenshots and summary come from
	/// </summary>
	Package BackendPackage;

	/// <summary>
	/// Download the package's screenshots on sbox.game, for the workshop item's previews. Videos are left out -
	/// Steam only takes them from YouTube.
	/// </summary>
	async Task<List<string>> DownloadMedia( string folderName, CancellationToken cancel )
	{
		var media = new List<string>();
		var screenshots = BackendPackage?.Screenshots ?? Array.Empty<Package.Screenshot>();

		// In the order they're in on sbox.game
		foreach ( var screenshot in screenshots.Where( x => !x.IsVideo ) )
		{
			var url = screenshot.Url;
			if ( string.IsNullOrEmpty( url ) ) continue;

			var bytes = await DownloadPreviewImage( url, cancel );
			if ( bytes is null ) continue;

			FileSystem.ProjectTemporary.CreateDirectory( folderName );
			var name = $"{folderName}/{media.Count}.jpg";
			FileSystem.ProjectTemporary.WriteAllBytes( name, bytes );

			media.Add( FileSystem.ProjectTemporary.GetFullPath( name ) );
		}

		return media;
	}

	/// <summary>
	/// Download an image from the backend, made into something Steam will take as a preview - cut
	/// <paramref name="square"/> for the main one. Null if it couldn't be.
	/// </summary>
	static async Task<byte[]> DownloadPreviewImage( string url, CancellationToken cancel, bool square = false )
	{
		if ( string.IsNullOrEmpty( url ) ) return null;

		try
		{
			return FitPreviewImage( await Sandbox.Utility.Web.GrabFile( url, cancel ), square );
		}
		catch ( Exception e ) when ( e is not OperationCanceledException )
		{
			Log.Warning( $"Couldn't get {url} for the workshop item ({e.Message})" );
			return null;
		}
	}

	/// <summary>
	/// The middle of this image, cut square - Steam shows workshop items' main thumbnails square. A new bitmap.
	/// </summary>
	public static Bitmap CropToSquare( Bitmap image )
	{
		var size = Math.Min( image.Width, image.Height );
		return image.Crop( new Rect( (image.Width - size) / 2, (image.Height - size) / 2, size, size ) );
	}

	/// <summary>
	/// A jpg of this image that fits Steam's preview limit - cut <paramref name="square"/> for the main one, no
	/// wider than 1920, and the quality brought down until it's under 1MB
	/// </summary>
	internal static byte[] FitPreviewImage( byte[] image, bool square = false )
	{
		if ( image is null || image.Length == 0 ) return null;

		using var loaded = Bitmap.CreateFromBytes( image );
		if ( loaded is null ) return null;

		using var cropped = square ? CropToSquare( loaded ) : null;
		return Storage.EncodePreviewJpeg( cropped ?? loaded );
	}

}
