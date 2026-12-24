using Sandbox.SteamApi;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// A download's ended - finished, or failed and why. Ones that never got going (an update check on
	/// something that's already up to date) end too, so only take it as finishing something you saw come down.
	/// </summary>
	internal static event Action<WorkshopDownload> DownloadEnded;

	/// <summary>
	/// Items we've asked Steam for, until it says how they went
	/// </summary>
	static readonly Dictionary<ulong, TaskCompletionSource<Failure?>> requested = new();

	internal static bool TryBeginPendingDownload( ulong id, out TaskCompletionSource<Failure?> pending )
	{
		if ( requested.TryGetValue( id, out pending ) )
			return false;

		pending = new( TaskCreationOptions.RunContinuationsAsynchronously );
		requested.Add( id, pending );
		return true;
	}

	/// <summary>
	/// Ask Steam for the latest of this item, at high priority - Steam holds normal ones back while the game's
	/// running. All callers waiting for this download receive the same Steam result.
	/// </summary>
	static Task<Failure?> RequestDownload( ulong id )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !TryBeginPendingDownload( id, out var pending ) ) return pending.Task;

		if ( !SteamNative.Workshop.DownloadItem( id, true ) )
		{
			FailDownload( id, CouldntStart );
			return pending.Task;
		}

		Log.Info( $"Downloading workshop item {NameOf( id )}" );

		// Find out what it's called while Steam gets going, so it has a name by the time it's coming down
		if ( ItemsById.Find( id ) is null )
			_ = FetchDownloadDetailsAsync( id );

		return pending.Task;
	}

	/// <summary>
	/// Steam says how a download went
	/// </summary>
	internal static void OnDownloadResult( ulong id, Result result )
	{
		if ( !requested.ContainsKey( id ) ) return;

		if ( result == Result.OK )
			End( id, null );
		else
			FailDownload( id, Explain( result ), result );
	}

	/// <summary>
	/// A download didn't work out - say so, and why
	/// </summary>
	static void FailDownload( ulong id, Failure failure, Result? result = null )
	{
		var code = result is { } r ? $" (Steam result {r} / {(int)r})" : "";
		var item = GetInstallInfo( id );
		var state = item is null ? "state unavailable" : $"{item.State}, {item.BytesDownloaded}/{item.BytesTotal} bytes";
		Log.Warning( $"Workshop item {id} didn't download: {failure.Message} - {failure.Help}{code} ({state})" );
		End( id, failure );
	}

	static void End( ulong id, Failure? failure )
	{
		if ( !requested.Remove( id, out var pending ) ) return;

		pending.SetResult( failure );
		if ( DownloadEnded is not { } ended ) return;

		var download = Describe( id, 0, 0 ) with { Error = failure?.Message, ErrorHelp = failure?.Help };
		foreach ( var notify in Delegate.EnumerateInvocationList( ended ) )
		{
			try
			{
				notify( download );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Workshop download handler failed for {id}" );
			}
		}
	}

	internal static void CancelDownloads()
	{
		foreach ( var id in requested.Keys.ToArray() )
			End( id, Explain( Result.Cancelled ) );
	}

	/// <summary>
	/// What's coming down from the workshop right now - only what Steam's actually sending, not what it's
	/// still to start. This asks Steam about each one, so poll it, don't call it every frame.
	/// </summary>
	internal static WorkshopDownload[] GetDownloads()
	{
		ThreadSafe.AssertIsMainThread();

		// Nothing to say - which is most of the time
		if ( requested.Count == 0 )
			return Array.Empty<WorkshopDownload>();

		var list = new List<WorkshopDownload>();

		foreach ( var id in requested.Keys )
		{
			// Nothing coming in yet - it's not a download until it is
			if ( GetInstallInfo( id ) is { BytesTotal: > 0 } item )
				list.Add( Describe( id, (long)item.BytesDownloaded, (long)item.BytesTotal ) );
		}

		return list.ToArray();
	}

	/// <summary>
	/// The item, called what it's called
	/// </summary>
	static WorkshopDownload Describe( ulong id, long downloaded, long total )
	{
		var item = ItemsById.Find( id );
		return new WorkshopDownload( id, item?.Title ?? "Workshop Item", item?.Thumbnail, downloaded, total );
	}

	static async Task FetchDownloadDetailsAsync( ulong id )
	{
		try
		{
			await QueryFilesAsync( [id], default );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't look up workshop item {id} ({e.Message})" );
		}
	}

	/// <summary>
	/// A failed download - what went wrong, short, and what that means and what to do about it
	/// </summary>
	internal readonly record struct Failure( string Message, string Help, bool ServiceFailure = false );

	static readonly Failure CouldntStart = new( "Steam wouldn't start it", "Try again in a moment", true );
	static readonly Failure Stalled = new( "Download stalled", "Check your connection", true );

	/// <summary>
	/// What one of Steam's results means for a workshop download
	/// </summary>
	internal static Failure Explain( Result result ) => result switch
	{
		Result.NoConnection or Result.Timeout or Result.ConnectFailed or Result.ServiceUnavailable or Result.RemoteCallFailed
			=> new( "Couldn't reach Steam", "Check your connection", true ),

		Result.Fail => new( "Steam Workshop couldn't download it", "Steam gave no reason. Restart Steam and try again", true ),

		Result.NotLoggedOn => new( "Steam is offline", "Log in to Steam to download" ),
		Result.FileNotFound => new( "Removed from the Workshop", "Its creator deleted it" ),
		Result.AccessDenied or Result.InsufficientPrivilege => new( "It's private", "Only its creator can get it" ),
		Result.Banned or Result.Revoked or Result.Disabled => new( "It's been taken down", "It broke the Workshop rules" ),
		Result.RegionLocked => new( "Not available here", "Steam blocks it in your region" ),
		Result.DiskFull => new( "Your disk is full", "Free up space, then try again" ),

		Result.IOFailure or Result.PersistFailed or Result.LockingFailed or Result.DataCorruption
			=> new( "Couldn't save it", "Restart the game and try again" ),

		Result.Busy or Result.LimitExceeded or Result.RateLimitExceeded or Result.Pending
			=> new( "Steam is busy", "Try again in a bit", true ),

		Result.Cancelled => new( "Download cancelled", "Steam cancelled it" ),

		_ => new( "Steam Workshop couldn't download it", $"Steam Workshop error: {result}" ),
	};
}
