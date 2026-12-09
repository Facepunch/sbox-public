using System;

namespace Sandbox;

public static partial class MenuUtility
{
	/// <summary>
	/// Subscribe to this Workshop item, so Steam keeps it installed and up to date
	/// </summary>
	public static void Subscribe( ulong workshopId )
	{
		Sandbox.Storage.Subscribe( workshopId );
	}

	/// <summary>
	/// Unsubscribe from this Workshop item. Steam uninstalls it when the game quits.
	/// </summary>
	public static void Unsubscribe( ulong workshopId )
	{
		Sandbox.Storage.Unsubscribe( workshopId );
	}

	/// <summary>
	/// Subscribe to this package's workshop item, so Steam keeps it installed and up to date, and it's
	/// available offline. Fetches the package first if all we've got is a search result. False if it
	/// isn't on the workshop.
	/// </summary>
	public static async Task<bool> SubscribeAsync( Package package )
	{
		var full = await FetchFullAsync( package );
		if ( full is not { InstallsFromWorkshop: true } ) return false;

		// So it can be played offline before it's ever been played
		full.RememberForOffline();

		Sandbox.Storage.Subscribe( full.WorkshopId );
		return true;
	}

	/// <summary>
	/// Install this package's workshop item and take its meta from it - its players, launch mode and maps are the
	/// ones it ships with, not the backend's. <paramref name="progress"/> is told the fraction downloaded as the install progresses.
	/// False if it isn't on the workshop, or couldn't be installed.
	/// </summary>
	public static async Task<bool> InstallWorkshopItemAsync( Package package, Action<float> progress = null, CancellationToken token = default )
	{
		if ( package is not { InstallsFromWorkshop: true } ) return false;

		var (folder, _) = await Sandbox.Storage.InstallAsync( package.WorkshopId,
			progress is null ? null : item => progress( item.DownloadFraction ), token );
		if ( folder is null ) return false;

		package.UseWorkshopMeta( folder );
		return true;
	}

	/// <summary>
	/// Unsubscribe from this package's workshop item. Steam uninstalls it when the game quits.
	/// </summary>
	public static async Task<bool> UnsubscribeAsync( Package package )
	{
		var id = await GetWorkshopIdAsync( package );
		if ( id == 0 ) return false;

		Sandbox.Storage.Unsubscribe( id );
		return true;
	}

	/// <summary>
	/// Open this package's Steam Workshop page - in the Steam overlay, or Steam itself without one. Fetches
	/// the package first if all we've got is a search result. False if it isn't on the workshop.
	/// </summary>
	public static async Task<bool> OpenWorkshopPageAsync( Package package )
	{
		var id = await GetWorkshopIdAsync( package );
		if ( id == 0 ) return false;

		if ( !Sandbox.SteamApi.SteamFriends.OpenWebOverlay( Sandbox.Storage.GetWorkshopUrl( id ) ) )
			OpenUrl( $"steam://url/CommunityFilePage/{id}" );

		return true;
	}

	/// <summary>
	/// A page of this workshop item's change notes, from 1 - newest first, <see cref="ChangeNotesPerPage"/> to a page.
	/// Null if they couldn't be got.
	/// </summary>
	public static Task<WorkshopChangeNotes> FetchWorkshopChangeNotesAsync( ulong id, int page = 1 )
		=> Sandbox.Storage.GetChangeNotesAsync( id, page );

	/// <summary>
	/// How many change notes come in a page from <see cref="FetchWorkshopChangeNotesAsync"/>
	/// </summary>
	public const int ChangeNotesPerPage = 10;

	/// <summary>
	/// How we've voted on this workshop item - true for up, false for down, null if we haven't, or Steam couldn't be asked
	/// </summary>
	public static Task<bool?> GetWorkshopVoteAsync( ulong id )
	{
		return Sandbox.Storage.GetVoteAsync( id );
	}

	/// <summary>
	/// Vote this workshop item up or down, on Steam. There's no taking a vote back, only changing it. False if Steam
	/// didn't take it.
	/// </summary>
	public static Task<bool> VoteOnWorkshopAsync( ulong id, bool up )
	{
		return Sandbox.Storage.SetVoteAsync( id, up );
	}

	/// <summary>
	/// Add this workshop item to our favourites on Steam, or take it off. False if Steam didn't take it.
	/// </summary>
	public static Task<bool> FavouriteOnWorkshopAsync( ulong id, bool favourite )
	{
		return Sandbox.Storage.SetFavouriteAsync( id, favourite );
	}

	/// <summary>
	/// What's downloaded from the Workshop on this machine - each item, what it is, how much room it takes, and whether
	/// it's subscribed to or just downloaded to play. Biggest first.
	/// </summary>
	public static async Task<WorkshopStorageItem[]> GetWorkshopStorageAsync()
	{
		var installed = await new Sandbox.Storage.Query { InstalledOnly = true }.Run();

		var items = installed?.Items ?? [];

		return items
			.Select( item => new WorkshopStorageItem( item, KindOf( item ),
				(long)(Sandbox.Storage.GetInstallInfo( item.Id )?.SizeOnDisk ?? 0), Sandbox.Storage.IsSubscribed( item.Id ) ) )
			.Where( x => x.Size > 0 )
			.OrderByDescending( x => x.Size )
			.ToArray();
	}

	static string KindOf( Sandbox.Storage.QueryItem item )
	{
		if ( item.Tags.Contains( "game", StringComparer.OrdinalIgnoreCase ) ) return "Game";
		if ( item.Tags.Contains( "map", StringComparer.OrdinalIgnoreCase ) ) return "Map";
		return "Addon";
	}

	/// <summary>
	/// Free up the room <paramref name="item"/> takes - unsubscribed, or a download that was only to play let go. Steam
	/// deletes it once the game's closed.
	/// </summary>
	public static void RemoveWorkshopDownload( WorkshopStorageItem item )
	{
		if ( item.Subscribed ) Sandbox.Storage.Unsubscribe( item.Item.Id );
		else Sandbox.Storage.RemoveDownloaded( item.Item.Id );
	}

	/// <summary>
	/// Play a YouTube video in this web panel, in YouTube's embedded player filling it with its own controls off - the
	/// <see cref="YouTubePlayer"/> is how to drive it. Null if that's not a YouTube video id.
	/// </summary>
	public static YouTubePlayer PlayYouTubeVideo( Sandbox.UI.WebPanel panel, string videoId )
	{
		if ( panel?.Surface is null || !YouTubePlayer.IsVideoId( videoId ) )
			return null;

		return new YouTubePlayer( panel, videoId );
	}

	/// <summary>
	/// Let Steam delete a package's workshop item we downloaded to play. It does in its own time.
	/// </summary>
	public static void RemoveDownloaded( Package package )
	{
		var id = package?.WorkshopFilesId ?? 0;
		if ( id != 0 ) Sandbox.Storage.RemoveDownloaded( id );
	}

	/// <summary>
	/// Is this package's files on the Steam Workshop? Search results don't say, so this fetches the full package if
	/// it has to - it's cached after that.
	/// </summary>
	public static async Task<bool> IsOnWorkshopAsync( Package package )
	{
		return await GetWorkshopIdAsync( package ) != 0;
	}

	/// <summary>
	/// This package's workshop item, if it's known without asking - it's the full package, or we've seen that. 0 if it
	/// isn't on the workshop, or we can't tell yet (<see cref="GetWorkshopIdAsync"/> finds out).
	/// </summary>
	public static ulong KnownWorkshopId( Package package ) => package?.WorkshopFilesId ?? 0;

	/// <summary>
	/// This package's workshop item - fetching the full package if all we've got is a search result. 0 if it isn't on the workshop.
	/// </summary>
	public static async Task<ulong> GetWorkshopIdAsync( Package package )
	{
		if ( package is null ) return 0;

		var id = package.WorkshopFilesId;
		if ( id != 0 ) return id;

		return (await FetchFullAsync( package ))?.WorkshopFilesId ?? 0;
	}

	/// <summary>
	/// The full package - search results don't have its meta. Cached after the first fetch.
	/// </summary>
	static async Task<Package> FetchFullAsync( Package package )
	{
		if ( package is null ) return null;
		if ( package.InstallsFromWorkshop ) return package;

		return await Package.FetchAsync( package.FullIdent, false );
	}

	/// <summary>
	/// What's coming down from the workshop right now - subscriptions, and packages we're about to play.
	/// Only what Steam's actually sending. This asks Steam about each one, so poll it every so often rather
	/// than every frame.
	/// </summary>
	public static (ulong Id, string Title, string Thumb, long Downloaded, long Total)[] GetWorkshopDownloads()
	{
		return Sandbox.Storage.GetDownloads().Select( x => (x.Id, x.Title, x.Thumb, x.Downloaded, x.Total) ).ToArray();
	}

	/// <summary>
	/// Be told when a download ends - finished, or failed with an error message and help text.
	/// Ones that never got going end too, so only take it as finishing something you saw come down. Dispose
	/// what this returns to stop.
	/// </summary>
	public static IDisposable OnWorkshopDownloadEnded( Action<(ulong Id, string Title, string Thumb, string Error, string ErrorHelp)> ended )
	{
		void OnEnded( WorkshopDownload item ) => ended?.Invoke( (item.Id, item.Title, item.Thumb, item.Error, item.ErrorHelp) );

		Sandbox.Storage.DownloadEnded += OnEnded;
		return new Sandbox.Utility.DisposeAction( () => Sandbox.Storage.DownloadEnded -= OnEnded );
	}
}

/// <summary>
/// Something downloaded from the Workshop, and the room it takes - from <see cref="MenuUtility.GetWorkshopStorageAsync"/>
/// </summary>
/// <param name="Item">What the Workshop says about it</param>
/// <param name="Kind">Game, Map or Addon</param>
/// <param name="Size">How much room it takes on disk, in bytes</param>
/// <param name="Subscribed">Subscribed to, rather than downloaded just to play</param>
public sealed record WorkshopStorageItem( Sandbox.Storage.QueryItem Item, string Kind, long Size, bool Subscribed );
