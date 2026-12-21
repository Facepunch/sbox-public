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

	/// <summary>
	/// Where the manifest went on disk before its URL was part of the name; still read when offline.
	/// </summary>
	string RevisionCacheKey => $"manifest.{AssetVersionId}";

	/// <summary>
	/// The revision and the manifest URL's query, which carries the revision's hash and the manifest's schema
	/// (<c>?v=6ae3a506&amp;s=2</c>): the same name is the same manifest. Null when the URL has no query.
	/// </summary>
	string ManifestCacheKey
	{
		get
		{
			var query = ManifestUrl?.IndexOf( '?' ) ?? -1;
			return query < 0 || query == ManifestUrl.Length - 1 ? null : $"manifest.{AssetVersionId}.{ManifestUrl[(query + 1)..]}";
		}
	}

	/// <summary>
	/// The manifest might not be immediately available until you've downloaded it. Callers that
	/// overlap, like a prefetch and the install it runs ahead of, share the one download. A download
	/// that fails leaves no manifest, so the next caller tries again instead of installing nothing.
	/// The same revision's manifest from an earlier install is read from disk instead.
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

		var key = AssetVersionId > 0 ? ManifestCacheKey : null;

		try
		{
			// Revisions don't change, so one we've had before is the one we'd download
			if ( key is not null )
			{
				var known = await Task.Run( () => ServiceCache.TryReadDisk<ManifestSchema>( key, out var m ) && m.Files is not null ? m : null );
				if ( known is not null )
				{
					_manifest = known;
					return;
				}
			}

			_manifest = await Utility.Web.DownloadJson<ManifestSchema>( ManifestUrl );

			// Good for installing again without downloading it, or offline
			if ( _manifest is not null && AssetVersionId > 0 )
				ServiceCache.WriteDisk( key ?? RevisionCacheKey, _manifest );
		}
		catch ( System.Exception e )
		{
			if ( AssetVersionId > 0 && (TryReadKnown( key, out var cached ) || TryReadKnown( RevisionCacheKey, out cached )) )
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

	static bool TryReadKnown( string key, out ManifestSchema manifest )
	{
		manifest = null;
		return key is not null && ServiceCache.TryReadDisk( key, out manifest );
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
