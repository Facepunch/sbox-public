using Sandbox.Services;
using System.Threading;

namespace Sandbox;

internal sealed class PackageRevision : Package.IRevision
{
	long Package.IRevision.VersionId => AssetVersionId;
	long Package.IRevision.FileCount => FileCount;
	long Package.IRevision.TotalSize => TotalSize;
	DateTimeOffset Package.IRevision.Created => Created;
	int Package.IRevision.EngineVersion => EngineVersion;
	ManifestSchema Package.IRevision.Manifest => _manifest;

	public long FileCount { get; set; }
	public long AssetVersionId { get; set; }
	public long TotalSize { get; set; }
	public string ManifestUrl { get; set; }
	public string Summary { get; set; }
	public DateTimeOffset Created { get; set; }
	public int EngineVersion { get; set; }
	public string Meta { get; set; }
	public string Changes { get; set; }

	ManifestSchema _manifest;
	Task _manifestDownload;

	string ManifestCacheKey => $"manifest.{AssetVersionId}";

	/// <summary>
	/// The manifest might not be immediately available until you've downloaded it. Callers that
	/// overlap, like a prefetch and the install it runs ahead of, share the one download. A download
	/// that fails leaves no manifest, so the next caller tries again instead of installing nothing.
	/// </summary>
	public Task DownloadManifestAsync( CancellationToken token )
	{
		if ( _manifest != null )
			return Task.CompletedTask;

		if ( token.IsCancellationRequested ) return Task.FromCanceled( token );
		return (_manifestDownload ??= DownloadManifestInternalAsync()).WaitAsync( token );
	}

	async Task DownloadManifestInternalAsync()
	{
		if ( string.IsNullOrEmpty( ManifestUrl ) )
		{
			_manifest = new ManifestSchema();
			return;
		}

		try
		{
			_manifest = await Utility.Web.DownloadJson<ManifestSchema>( ManifestUrl );

			// Revisions don't change, so this is good for installing offline later
			if ( _manifest is not null && AssetVersionId > 0 )
				ServiceCache.WriteDisk( ManifestCacheKey, _manifest );
		}
		catch ( System.Exception e )
		{
			if ( AssetVersionId > 0 && ServiceCache.TryReadDisk<ManifestSchema>( ManifestCacheKey, out var cached ) )
			{
				Log.Info( $"Manifest: Couldn't download, using the one we had for revision {AssetVersionId} ({e.Message})" );
				_manifest = cached;
				return;
			}

			Log.Warning( e, $"Manifest: Couldn't load manifest ({e.Message})" );
		}
		finally
		{
			_manifestDownload = null;
		}
	}

	internal static PackageRevision FromDto( Sandbox.Services.PackageVersion x )
	{
		return new PackageRevision
		{
			FileCount = x.FileCount,
			AssetVersionId = x.AssetVersionId,
			TotalSize = x.TotalSize,
			ManifestUrl = x.ManifestUrl,
			Created = x.Created,
			Summary = x.Changes,
			EngineVersion = x.EngineVersion,
			Meta = x.Meta,
			Changes = x.Changes,
		};
	}
}
