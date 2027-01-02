using Sandbox.SteamApi;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// Every item on this machine, by workshop id - the ones we're subscribed to, and the ones we've downloaded to play
	/// </summary>
	static HashSet<ulong> installed = new();

	static HashSet<ulong> subscribed = new();

	internal static event Action SubscriptionsChanged;

	/// <summary>
	/// Fired when Steam reports that a Workshop item has finished installing.
	/// </summary>
	internal static event Action<ulong> ItemInstalled;

	// Local actions update subscribed optimistically. Compare Steam's confirmed lists to refresh item statistics.
	static HashSet<ulong> confirmedSubscriptions;

	/// <summary>
	/// Downloaded items we've told Steam it can delete. It does in its own time, and until then still lists them.
	/// </summary>
	static readonly HashSet<ulong> removed = new();

	/// <summary>
	/// Download the latest version of this item - unless it's mounted, Steam rewriting files we're using
	/// breaks things. It's picked up again once it isn't, see <see cref="OnPackagesUnmounted"/>.
	/// </summary>
	static void StartUpdate( ulong id )
	{
		if ( !WorkshopFileSystem.IsInUse( id ) )
			_ = RequestDownload( id );
	}

	/// <summary>
	/// Packages were unmounted - anything that wanted updating while they were can be now
	/// </summary>
	internal static void OnPackagesUnmounted()
	{
		Refresh();
		_ = CheckForUpdatesAsync();
	}

	/// <summary>
	/// Subscribe to a workshop item, so Steam keeps it installed and up to date
	/// </summary>
	internal static void Subscribe( ulong id )
	{
		if ( id == 0 ) return;

		SteamNative.Workshop.SubscribeItem( id );
		Log.Info( $"Subscribed to workshop item {NameOf( id )}" );

		// Steam tells us it's done in a callback, until then assume it worked
		var changed = subscribed.Add( id );
		removed.Remove( id );

		// Left to itself, Steam holds subscriptions back while the game's running - start it now
		StartUpdate( id );
		if ( changed ) SubscriptionsChanged?.Invoke();
	}

	/// <summary>
	/// Unsubscribe from a workshop item. Steam uninstalls it after the game quits.
	/// </summary>
	internal static void Unsubscribe( ulong id )
	{
		if ( id == 0 ) return;

		SteamNative.Workshop.UnsubscribeItem( id );
		Log.Info( $"Unsubscribed from workshop item {NameOf( id )}" );
		var changed = subscribed.Remove( id );

		End( id, Explain( Result.Cancelled ) );
		if ( changed ) SubscriptionsChanged?.Invoke();
	}

	/// <summary>
	/// Tell Steam it can delete an item we downloaded to play. Doesn't touch subscriptions.
	/// </summary>
	internal static void RemoveDownloaded( ulong id )
	{
		if ( subscribed.Contains( id ) ) return;

		SteamNative.Workshop.MarkDownloadedItemAsUnused( id );
		removed.Add( id );
		installed.Remove( id );
	}

	static bool subscriptionsInitialized;

	internal static void ClientShutdown()
	{
		lock ( installReadLock ) SteamNative.Workshop.ShutdownClientQueries();

		if ( Application.IsDedicatedServer ) return;

		subscriptionsInitialized = false;
		confirmedSubscriptions = null;
		CancelDownloads();
	}

	internal static void OnSubscriptionsChanged()
	{
		if ( subscriptionsInitialized ) Refresh();
	}

	internal static void OnItemInstalled( ulong id )
	{
		// Complete any pending download waiter if Steam reports installation directly.
		if ( requested.ContainsKey( id ) )
			OnDownloadResult( id, Result.OK );

		if ( subscriptionsInitialized )
		{
			Log.Info( $"Workshop item {NameOf( id )} downloaded" );
			MarkInstalled( id );
		}

		if ( ItemInstalled is not { } installedHandlers ) return;

		foreach ( var notify in Delegate.EnumerateInvocationList( installedHandlers ) )
		{
			try
			{
				notify( id );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Workshop item-installed handler failed for {id}" );
			}
		}
	}

	/// <summary>
	/// Start tracking what we've got, download any subscriptions that are missing, and update any that are out of date
	/// </summary>
	internal static void InitializeSubscriptions( IEnumerable<ulong> serverItems = null )
	{
		subscriptionsInitialized = true;
		if ( serverItems is not null )
			subscribed = serverItems.ToHashSet();

		Refresh();

		// Dedicated servers install their configured items during startup.
		if ( serverItems is null )
			_ = CheckForUpdatesAsync();
	}

	/// <summary>
	/// One item finished installing. <see cref="Refresh"/> would rebuild every item from Steam to find that out.
	/// </summary>
	static void MarkInstalled( ulong id )
	{
		if ( !subscribed.Contains( id ) && removed.Contains( id ) )
			return;

		installed.Add( id );
	}

	/// <summary>
	/// Re-read what we've got from Steam
	/// </summary>
	static void Refresh()
	{
		ThreadSafe.AssertIsMainThread();

		var previousMembership = subscribed;
		var subscribedItems = ReadItems( SteamNative.Workshop.GetSubscribedJson() );
		var downloadedItems = ReadItems( SteamNative.Workshop.GetDownloadedJson() );

		if ( !Application.IsDedicatedServer )
		{
			subscribed = subscribedItems.Select( x => x.PublishedFileId ).ToHashSet();
			if ( confirmedSubscriptions is { } previous )
			{
				previous.SymmetricExceptWith( subscribed );
				_ = RefreshChangedItemsAsync( previous );
			}

			confirmedSubscriptions = subscribed.ToHashSet();
		}

		// Steam downloads subscriptions when it gets round to it - ask for them, so they come down now and we
		// hear how they went
		foreach ( var item in subscribedItems.Where( x => x.NeedsDownload() || x.IsDownloading ) )
			StartUpdate( item.PublishedFileId );

		var found = new HashSet<ulong>();

		foreach ( var item in subscribedItems.Concat( downloadedItems ) )
		{
			if ( !item.IsInstalled )
				continue;

			if ( !subscribed.Contains( item.PublishedFileId ) && removed.Contains( item.PublishedFileId ) )
				continue;

			found.Add( item.PublishedFileId );
		}

		installed = found;
		if ( !previousMembership.SetEquals( subscribed ) ) SubscriptionsChanged?.Invoke();
	}

	/// <summary>
	/// What to call an item in the log - its id, and its title if we know it
	/// </summary>
	static string NameOf( ulong id )
	{
		var title = ItemsById.Find( id )?.Title;
		return string.IsNullOrEmpty( title ) ? $"{id}" : $"{id} ({title})";
	}

	static InstallInfo[] ReadItems( string json )
	{
		return string.IsNullOrEmpty( json ) ? Array.Empty<InstallInfo>() : Json.Deserialize<InstallInfo[]>( json ) ?? Array.Empty<InstallInfo>();
	}

	/// <summary>
	/// Update any subscriptions that are older than what's on the workshop
	/// </summary>
	static async Task CheckForUpdatesAsync()
	{
		if ( !IsSteamOnline() ) return;

		var ids = subscribed.Where( installed.Contains ).ToList();
		if ( ids.Count == 0 ) return;

		try
		{
			var result = await QueryFilesAsync( ids, default, 0 );
			foreach ( var latest in result.Items )
			{
				if ( !subscriptionsInitialized ) return;
				var item = await ReadInstallInfoAsync( latest.Id, default );
				if ( !subscriptionsInitialized || !subscribed.Contains( latest.Id ) ) continue;
				if ( item is not { IsInstalled: true, IsDownloading: false } ) continue;

				if ( item.NeedsDownload( latest ) )
				{
					Log.Info( $"Workshop item {latest.Id} ({latest.Title}) has an update" );
					StartUpdate( latest.Id );
				}
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't check workshop items for updates ({e.Message})" );
		}
	}
}
