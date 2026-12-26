using Sandbox.SteamApi;
using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// Whether the current Steam account subscribes to this Workshop item.
	/// </summary>
	public static bool IsSubscribed( ulong workshopId ) => workshopId != 0 && subscribed.Contains( workshopId );

	/// <summary>
	/// Whether this Workshop item is installed on this machine.
	/// </summary>
	public static bool IsInstalled( ulong workshopId ) => workshopId != 0 && GetInstallInfo( workshopId ) is { IsInstalled: true };

	/// <summary>
	/// Whether this Workshop item was downloaded locally without a subscription.
	/// </summary>
	public static bool IsDownloadedOnly( ulong workshopId ) => workshopId != 0 && installed.Contains( workshopId ) && !subscribed.Contains( workshopId );

	/// <summary>
	/// Checks Steam's update flag and the installed version against the item's last update time.
	/// Returns false when the item is missing or has no local installation.
	/// </summary>
	public static bool NeedsUpdate( QueryItem item )
	{
		if ( item is null || item.Id == 0 ) return false;

		return GetInstallInfo( item.Id ) is { IsInstalled: true } info && info.NeedsDownload( item );
	}

	/// <summary>
	/// Steam's EItemState
	/// </summary>
	[Flags]
	internal enum ItemState : uint
	{
		None = 0,
		Subscribed = 1,
		LegacyItem = 2,
		Installed = 4,
		NeedsUpdate = 8,
		Downloading = 16,
		DownloadPending = 32,
	}

	/// <summary>
	/// What Steam knows about a workshop item on this machine
	/// </summary>
	internal sealed class InstallInfo
	{
		/// <summary>
		/// Steam Workshop ID of the item.
		/// </summary>
		public ulong PublishedFileId { get; set; }

		/// <summary>
		/// Item state flags reported by Steam.
		/// </summary>
		public ItemState State { get; set; }

		/// <summary>
		/// Local path to the installed files.
		/// </summary>
		public string InstallFolder { get; set; }

		/// <summary>
		/// Bytes occupied by the installation.
		/// </summary>
		public ulong SizeOnDisk { get; set; }

		/// <summary>
		/// When the installed copy was last updated on the workshop, in unix seconds
		/// </summary>
		public long Timestamp { get; set; }

		/// <summary>
		/// Bytes Steam has received for the active download.
		/// </summary>
		public ulong BytesDownloaded { get; set; }

		/// <summary>
		/// Total bytes expected for the active download.
		/// </summary>
		public ulong BytesTotal { get; set; }

		/// <summary>
		/// Fraction of the download received, or zero while the total size is unknown.
		/// </summary>
		internal float DownloadFraction => BytesTotal > 0 ? (float)((double)BytesDownloaded / BytesTotal) : 0f;

		internal bool IsInstalled => State.HasFlag( ItemState.Installed ) && !string.IsNullOrEmpty( InstallFolder );
		internal bool IsDownloading => (State & (ItemState.Downloading | ItemState.DownloadPending)) != 0;

		// Zero is an unknown revision, never proof that two installs match.
		internal bool MatchesHost( long? requiredVersion ) =>
			requiredVersion is > 0 && Timestamp == requiredVersion && IsInstalled && !State.HasFlag( ItemState.Downloading );

		/// <summary>
		/// Steam can miss an update flag. When Workshop details are available, also compare the timestamps.
		/// </summary>
		internal bool NeedsDownload( QueryItem latest = null )
		{
			return !IsInstalled || State.HasFlag( ItemState.NeedsUpdate )
				|| (latest is not null && latest.Updated.ToUnixTimeSeconds() > Timestamp);
		}
	}

	/// <summary>
	/// How long a download can go without transferring bytes before we give up on it
	/// </summary>
	internal const double StallTimeout = 60.0;

	/// <summary>
	/// How long Steam can spend verifying, unpacking, or committing an item once all bytes have arrived
	/// </summary>
	internal const double VerifyTimeout = 300.0;

	/// <summary>
	/// How long an unattended dedicated server tolerates a paused transfer before giving up on it
	/// </summary>
	internal const double DedicatedServerStallTimeout = 180.0;

	/// <summary>
	/// How long after we ask for a download we wait for Steam to start on it
	/// </summary>
	internal const double StartGrace = 15.0;

	/// <summary>
	/// Tracks byte and state progress during a Workshop download so Steam's post-transfer
	/// verify/unpack/commit phase is not misclassified as a network stall.
	/// </summary>
	internal struct DownloadStallTracker
	{
		ulong lastBytes;
		ItemState lastState;
		double lastMoved;
		readonly double asked;

		internal DownloadStallTracker( InstallInfo initial, double now )
		{
			lastBytes = initial?.BytesDownloaded ?? 0;
			lastState = initial?.State ?? ItemState.None;
			lastMoved = now;
			asked = now;
		}

		internal bool CheckStalled( InstallInfo item, double now, bool isDedicatedServer )
		{
			if ( item is not null && (item.BytesDownloaded != lastBytes || item.State != lastState) )
			{
				lastBytes = item.BytesDownloaded;
				lastState = item.State;
				lastMoved = now;
				return false;
			}

			// Once all bytes are received, Steam stops advancing BytesDownloaded while verifying,
			// unpacking, and committing files on disk.
			var isVerifying = item is { BytesTotal: > 0 } && item.BytesDownloaded >= item.BytesTotal;
			var timeout = isVerifying
				? VerifyTimeout
				: (isDedicatedServer ? DedicatedServerStallTimeout : StallTimeout);

			if ( now - lastMoved > timeout )
				return true;

			return !isVerifying && item is { IsDownloading: false } && item.NeedsDownload() && now - asked >= StartGrace;
		}
	}

	/// <summary>
	/// How old an answer Steam can give when checking an installed item is the latest. A load asks twice in a few
	/// seconds, prefetching then installing, and each fresh query took a third of a second.
	/// </summary>
	const int OutdatedCheckAge = 30;

	/// <summary>
	/// Get what Steam knows about this item, without downloading anything. Null if there's no Steam.
	/// </summary>
	internal static InstallInfo GetInstallInfo( ulong id )
	{
		var json = SteamNative.Workshop.GetItemJson( id );
		if ( string.IsNullOrEmpty( json ) ) return null;

		return Json.Deserialize<InstallInfo>( json );
	}

	// Steam can block on IPC or disk on the first install check. Serialize those reads
	// with client shutdown, leaving download state and callbacks on the calling thread.
	static readonly object installReadLock = new();

	static Task<InstallInfo> ReadInstallInfoAsync( ulong id, CancellationToken token ) =>
		ReadInstallDataAsync( () => GetInstallInfo( id ), token );

	internal static Task<InstallInfo[]> ReadInstallBatchAsync( ulong[] ids, CancellationToken token ) =>
		ReadInstallDataAsync( () => ids.Select( GetInstallInfo ).ToArray(), token );

	static async Task<T> ReadInstallDataAsync<T>( Func<T> read, CancellationToken token ) where T : class
	{
		token.ThrowIfCancellationRequested();
		if ( Application.IsDedicatedServer || !SteamClient.IsValid || SynchronizationContext.Current is null )
			return read();

		var session = SteamClient.Session;
		var item = await Task.Run( () =>
		{
			lock ( installReadLock )
			{
				token.ThrowIfCancellationRequested();
				if ( !SteamClient.IsValid || session != SteamClient.Session ) return null;
				return read();
			}
		}, token );

		token.ThrowIfCancellationRequested();
		return SteamClient.IsValid && session == SteamClient.Session ? item : null;
	}

	/// <summary>
	/// Resolves a local installation when Steam has no usable folder. SceneLab uses the game's Steam libraries.
	/// </summary>
	internal static Func<ulong, string> InstallFallback { get; set; }

	/// <summary>
	/// Timestamp of the installed item in Unix seconds, or zero if there is no installation.
	/// </summary>
	internal static long GetInstalledVersion( ulong id ) => GetInstallInfo( id ) is { IsInstalled: true } item ? item.Timestamp : 0;

	/// <summary>
	/// Only shared by optional addons in one startup batch. A missing or private item tells us
	/// nothing about Steam's ability to serve the next one.
	/// </summary>
	internal sealed class AddonDownloads
	{
		int consecutiveFailures;
		internal bool LocalOnly => consecutiveFailures >= 2;

		internal void Record( Failure? failure )
		{
			if ( failure is null ) consecutiveFailures = 0;
			if ( failure is not { ServiceFailure: true } ) return;
			consecutiveFailures++;
			if ( LocalOnly )
				Log.Warning( "Steam repeatedly failed to download Workshop addons. Using installed copies for the rest of this load." );
		}

		// Steam can queue an update without starting the transfer. Don't mount files being rewritten.
		internal static string LocalFolder( InstallInfo item ) =>
			item is { IsInstalled: true } && !item.State.HasFlag( ItemState.Downloading ) ? item.InstallFolder : null;
	}

	/// <summary>
	/// Returns the installed folder and Steam's download outcome. A failed update may leave a usable older copy.
	/// </summary>
	internal static async Task<(string Folder, string Error)> InstallAsync( ulong id, Action<InstallInfo> progress = null, CancellationToken token = default, AddonDownloads addons = null, long? requiredVersion = null )
	{
		// A dedicated server downloads through the game server, which might not be up yet
		if ( Application.IsDedicatedServer )
			await Sandbox.Network.DedicatedServer.LogOnToSteamAsync();

		var item = await ReadInstallInfoAsync( id, token );

		// Offline, use the local copy. Steam would leave a download pending indefinitely.
		if ( item is null || !IsSteamOnline() )
			return (item is { IsInstalled: true } ? item.InstallFolder : InstallFallback?.Invoke( id ), null);

		// Being asked for it again, so it's not to be thrown away
		removed.Remove( id );

		// In use - what's mounted is what we've got, Steam rewriting files we're using breaks things
		if ( item.IsInstalled && WorkshopFileSystem.IsInUse( id ) )
			return (item.InstallFolder, null);

		// Steam's latest may be newer than the server. Don't start an unnecessary update.
		if ( item.MatchesHost( requiredVersion ) && !item.IsDownloading && !requested.ContainsKey( id ) )
			return (item.InstallFolder, null);

		if ( addons?.LocalOnly == true )
			return AddonDownloads.LocalFolder( item ) is { } local
				? (local, null)
				: (null, "Skipped after repeated Steam download failures");

		Failure? failure = null;
		if ( requested.ContainsKey( id ) || await NeedsDownloadAsync( item, token, addons is not null ) )
		{
			var completion = RequestDownload( id );
			var stallTracker = new DownloadStallTracker( item, RealTime.NowDouble );

			while ( !completion.IsCompleted )
			{
				await Task.Delay( 50, token );
				if ( completion.IsCompleted ) break;

				item = GetInstallInfo( id );
				if ( item is not null ) progress?.Invoke( item );

				if ( stallTracker.CheckStalled( item, RealTime.NowDouble, Application.IsDedicatedServer ) )
				{
					FailDownload( id, Stalled );
				}
			}

			failure = await completion;
			addons?.Record( failure );
			item = GetInstallInfo( id );
		}

		// A background download may already have been in flight. Check what Steam left on disk.
		if ( failure is { } failed && requiredVersion.HasValue && item?.MatchesHost( requiredVersion ) != true )
			return (null, $"{failed.Message}: {failed.Help}");

		var folder = addons is not null && failure is not null
			? AddonDownloads.LocalFolder( item )
			: item is { IsInstalled: true } ? item.InstallFolder : null;
		if ( folder is not null ) MarkInstalled( id );

		return (folder ?? InstallFallback?.Invoke( id ), failure is { } reason ? $"{reason.Message}: {reason.Help}" : null);
	}

	/// <summary>
	/// Fetch current timestamps together before mounting addons in order. If Steam doesn't
	/// respond, use the last known timestamps and local update flags for this batch.
	/// </summary>
	internal static async Task PrefetchInstallDetailsAsync( IReadOnlyList<QueryItem> addons, CancellationToken token )
	{
		if ( addons.Count == 0 || !IsSteamOnline() ) return;

		var oldest = WorkshopItemCache.OldestResponse( OutdatedCheckAge );
		var ids = addons.Where( x => x.InstalledAddonFolder is null && ItemsById.Find( x.Id, oldest ) is null ).Select( x => x.Id ).ToArray();
		if ( ids.Length == 0 ) return;

		try
		{
			// Steam's cache age counts toward the 30 second limit, so request a fresh batch.
			await QueryFilesAsync( ids, token, 0 );
		}
		catch ( Exception e ) when ( e is not OperationCanceledException and not OutOfMemoryException )
		{
			Log.Warning( e, "Couldn't prefetch Workshop addon details" );
		}
	}

	/// <summary>
	/// Consults Workshop details only when Steam considers the installed copy current.
	/// </summary>
	static async Task<bool> NeedsDownloadAsync( InstallInfo info, CancellationToken token, bool prefetched )
	{
		if ( info.IsDownloading || info.NeedsDownload() ) return true;

		// Startup already queried the batch. Don't repeat a timed-out request for every addon.
		if ( prefetched ) return info.NeedsDownload( ItemsById.Find( info.PublishedFileId ) );

		var latest = ItemsById.Find( info.PublishedFileId, WorkshopItemCache.OldestResponse( OutdatedCheckAge ) )
			?? await GetItemAsync( info.PublishedFileId, token, OutdatedCheckAge );
		return info.NeedsDownload( latest );
	}

	// Dedicated servers log on through the game server and have no Steam user.
	static bool IsSteamOnline() => !SteamNative.User.IsAvailable() || SteamNative.User.IsLoggedOn();
}
