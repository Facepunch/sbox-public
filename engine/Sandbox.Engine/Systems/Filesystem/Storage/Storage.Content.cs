using Sandbox.Internal;
using Sandbox.Menu;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	// Steam can leave the old folder in place on a failed update. A client must fail
	// the install so the join stops before mounting that copy or running scripts.
	internal static string MountableFolder( string folder, string error, bool client )
		=> client && error is not null ? null : folder;

	/// <summary>
	/// Installs Workshop content with shared loading progress and download diagnostics.
	/// </summary>
	internal static async Task<string> InstallContentAsync( ulong id, string title, ILoadingInterface loading, CancellationToken token, bool prefetch = false, string ident = null, AddonDownloads addons = null )
	{
		using var textureDownload = TextureWebStreaming.BeginDownload();
		var client = Networking.IsClient && !prefetch && addons is null;
		ident ??= id.ToString( System.Globalization.CultureInfo.InvariantCulture );
		var progress = LoadingProgress.Create( $"Downloading '{title}'" );

		// Its place among the load's downloads - unless another download of it's already filling that in
		var tracked = LoadingScreen.TrackDownload( ident, title );
		if ( tracked is { IsDownloading: true } ) tracked = null;

		// How much Steam sent - nothing if it already had the latest
		long downloadedSize = 0;

		// When we'd asked Steam for it (progress only comes once we have), and when the first bytes came in
		var sw = Stopwatch.StartNew();
		double? asked = null;
		double? started = null;

		void OnProgress( InstallInfo item )
		{
			if ( asked is null && item.BytesTotal == 0 )
				loading?.LoadingProgress( LoadingProgress.Create( item.IsInstalled ? $"Updating '{title}'" : $"Installing '{title}'" ) );

			asked ??= sw.Elapsed.TotalSeconds;
			if ( item.BytesDownloaded > 0 ) started ??= sw.Elapsed.TotalSeconds;

			var total = (long)item.BytesTotal;
			if ( total == 0 ) return;

			downloadedSize = Math.Max( downloadedSize, total );
			progress.TotalSize = total;
			progress.Fraction = item.DownloadFraction;
			loading?.LoadingProgress( progress );

			if ( tracked is not null )
			{
				tracked.IsComplete = false;
				tracked.IsDownloading = true;
				tracked.TotalSize = total;
				tracked.Downloaded = (long)item.BytesDownloaded;
			}
		}

		//
		// Report how it went, as a backend download reports itself - so the two can be compared. The time's split
		// up: checking the item's up to date until we asked Steam for it, Steam getting going until it started
		// sending, then the transfer - the part to compare against a backend download.
		//
		void Record( string outcome, string reason, double seconds, string installedIn )
		{
			var askedAt = asked ?? seconds;
			var startedAt = started ?? seconds;

			var metric = new Api.Events.EventRecord( "package.download" );
			metric.SetValue( "ident", ident );
			metric.SetValue( "source", "workshop" );
			metric.SetValue( "workshop_id", id );
			metric.SetValue( "outcome", outcome );
			if ( reason is not null ) metric.SetValue( "reason", reason );
			metric.SetValue( "size_sum", downloadedSize );
			metric.SetValue( "prefetch", prefetch );
			metric.SetValue( "time", seconds );
			metric.SetValue( "check_time", askedAt );
			metric.SetValue( "wait_time", startedAt - askedAt );
			metric.SetValue( "transfer_time", seconds - startedAt );

			if ( outcome == "ok" )
			{
				var fileCount = System.IO.Directory.EnumerateFiles( installedIn, "*", System.IO.SearchOption.AllDirectories ).Count();
				metric.SetValue( "files", fileCount );
				Api.Activity.CurrentLoad?.Downloaded( downloadedSize, fileCount, seconds );
			}

			metric.Submit();
		}

		string folder;
		double installSeconds;
		string error;

		try
		{
			(folder, error) = await InstallAsync( id, OnProgress, token, addons );
			installSeconds = sw.Elapsed.TotalSeconds;
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			// Only a download that got going, not one given up on while checking it's up to date or after it finished
			if ( asked is not null )
				Record( "cancelled", null, sw.Elapsed.TotalSeconds, null );

			throw;
		}
		finally
		{
			if ( tracked is not null )
			{
				tracked.IsDownloading = false;
				tracked.IsComplete = true;
			}
		}

		// Failing to update can still leave the old version installed to carry on with - it's still a failed download
		if ( folder is null || error is not null )
			Record( "failed", error ?? "Steam unavailable", installSeconds, folder );
		else if ( downloadedSize > 0 )
			Record( "ok", null, installSeconds, folder );
		else
			Api.Activity.CurrentLoad?.Downloaded( 0, 0, 0 );

		folder = MountableFolder( folder, error, client );
		if ( folder is null )
		{
			Log.Warning( $"Couldn't install workshop item {id} for {ident}" );
			return null;
		}

		progress.Title = $"Download '{title}' Complete";
		progress.Fraction = 1;
		loading?.LoadingProgress( progress );

		return folder;
	}
}
