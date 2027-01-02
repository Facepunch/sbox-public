using Sandbox.Engine;
using System;
using System.Text.Json.Nodes;
using System.Threading;

namespace Editor;

public static partial class AssetSystem
{
	internal static CloudAssetDirectory CloudDirectory { get; set; }

	/// <inheritdoc cref="InstallAsync(Package, bool, Action{float}, CancellationToken)"/>
	public static async Task<Asset> InstallAsync( string packageIdent, bool skipIfInstalled = true, Action<float> loading = null, CancellationToken token = default )
	{
		loading?.Invoke( 0.0f );
		var package = await Package.FetchAsync( packageIdent, false, false );
		return await InstallAsync( package, skipIfInstalled, loading, token );
	}

	/// <summary>
	/// Returns the primary asset from a registered project or installs the published package into the cloud directory.
	/// </summary>
	/// <param name="package"></param>
	/// <param name="skipIfInstalled">Keep the installed revision, downloading any missing or incomplete files.</param>
	/// <param name="loading"></param>
	/// <param name="token"></param>
	/// <exception cref="AggregateException">One or more files failed to download or verify. The package is not marked installed.</exception>
	public static async Task<Asset> InstallAsync( Package package, bool skipIfInstalled = true, Action<float> loading = null, CancellationToken token = default )
	{
		ThreadSafe.AssertIsMainThread();

		if ( package == null )
			return null;

		if ( Project.FindByIdent( package.FullIdent ) is { } project )
		{
			token.ThrowIfCancellationRequested();
			var path = project.Package.PrimaryAsset;
			if ( string.IsNullOrWhiteSpace( path ) || project.AssetsFileSystem?.FileExists( path ) != true )
				return null;

			var fullPath = project.AssetsFileSystem.GetFullPath( path );
			return FindByPath( fullPath ) ?? RegisterFile( fullPath );
		}

		if ( package.Revision == null )
			return null;

		if ( !CanCloudInstall( package ) )
			return null;

		// Selecting an asset can give us the latest package. Restore files from the installed
		// revision so a missing dependency doesn't silently upgrade the project.
		var installed = skipIfInstalled ? CloudDirectory.FindPackage( package.FullIdent ) : null;
		var complete = installed is not null && await CloudDirectory.ValidatePackageAsync( installed, token );
		if ( installed is not null && !ReferenceEquals( installed, CloudDirectory?.FindPackage( package.FullIdent ) ) )
			return null; // Uninstalled or replaced while checking the files.

		package = installed ?? package;
		if ( !complete )
		{
			// download the manifest
			await package.Revision.DownloadManifestAsync( token );

			using var suppressWatchers = FileWatch.Suppress();
			var downloaded = await DownloadCloudFiles( package, loading, token );

			foreach ( var file in package.Revision.Manifest.Files )
			{
				var fullPath = FileSystem.Cloud.GetFullPath( file.Path );

				// A file that was already on disk and is already an asset was registered by the asset system's
				// own scan, and hasn't changed since - registering it again is a slow native call for nothing.
				// Anything just written, or not known yet, is registered as before.
				var asset = downloaded.Contains( file.Path ) ? null : FindByPath( fullPath );
				if ( asset is not null )
				{
					asset.TryLoadGameResource( typeof( GameResource ), out _, true );
				}
				else
				{
					asset = RegisterFile( fullPath );
				}

				if ( asset is null )
					continue;

				// New ones can't be found by path until the next frame, and whoever's installing this looks for it now
				if ( FindByPath( fullPath ) is null )
					UpdateAsset( asset );

				asset.Package = package;

				// update ref version on any assets that depend on this
				ReplaceReferences( asset.GetDependants( false ), package, package );
			}

			CloudDirectory.AddPackage( package );
			EditorEvent.Run( "package.changed.installed", package );
		}

		return FindByPath( package.PrimaryAsset );
	}

	internal static void UninstallPackage( Package package )
	{
		if ( !IsCloudInstalled( package ) )
		{
			return;
		}

		var contents = GetPackageFiles( package );
		CloudDirectory.RemovePackage( package );

		foreach ( var file in contents )
		{
			var fullPath = FileSystem.Cloud.GetFullPath( file );
			var asset = FindByPath( fullPath );

			if ( asset is null || asset.Package != package )
				continue;

			var requiredBy = CloudDirectory.FindPackages( fullPath, file ).FirstOrDefault();
			if ( requiredBy == null )
			{
				// no other package needs this, we can delete it
				asset.Delete();
			}
			else
			{
				// update any assets that depend on this to point to the package that remains
				ReplaceReferences( asset.GetDependants( false ), package, requiredBy );
				asset.Package = requiredBy;
			}
		}
	}

	/// <summary>
	/// Replaces any references in <paramref name="assets"/> to <paramref name="fromPackage"/> with a reference to <paramref name="toPackage"/>
	/// (does a replace by ident to avoid having to open the map etc)
	/// </summary>
	private static void ReplaceReferences( IEnumerable<Asset> assets, Package fromPackage, Package toPackage )
	{
		if ( assets.Count() < 1 ) return;

		string newIdent = toPackage?.GetVersionedIdent();
		string projectPath = Project.Current.GetAssetsPath().Replace( '\\', '/' );

		foreach ( var asset in assets )
		{
			// more bs
			if ( !asset.AbsolutePath.StartsWith( projectPath, StringComparison.OrdinalIgnoreCase ) )
				continue;

			if ( !asset.AssetType.IsGameResource )
			{
				var config = asset?.Publishing?.ProjectConfig;
				if ( config is null || config.EditorReferences is null )
					continue;

				int count = config.EditorReferences.RemoveAll( fromPackage.IsNamed );

				if ( count > 0 )
				{
					if ( newIdent != null && !config.EditorReferences.Contains( newIdent ) )
						config.EditorReferences.Add( newIdent );

					config.EditorReferences = config.EditorReferences.OrderBy( x => x ).ToList();
					asset.MetaData.Set( "publish", asset.Publishing );
				}
			}
			else if ( typeof( GameResource ).IsAssignableFrom( asset.AssetType.ResourceType ) && asset.LoadResource() is GameResource gameResource )
			{
				string filename = asset.GetSourceFile( true );
				if ( string.IsNullOrWhiteSpace( filename ) )
					continue;

				var json = System.IO.File.ReadAllText( filename );

				if ( JsonNode.Parse( json ) is not JsonObject jso )
					continue;

				if ( jso["__references"] is not JsonArray references )
					continue;

				var newReferences = references.Select( x => x.ToString() ).ToList();
				int count = newReferences.RemoveAll( fromPackage.IsNamed );

				if ( count > 0 )
				{
					if ( newIdent != null && !newReferences.Contains( newIdent ) )
						newReferences.Add( newIdent );

					jso["__references"] = JsonValue.Create( newReferences.OrderBy( x => x ) );

					gameResource.SaveToDisk( filename, jso.ToJsonString( Json.options ) );
				}
			}
		}
	}

	/// <summary>
	/// Gets the locally installed package revision by ident
	/// </summary>
	public static Package.IRevision GetInstalledRevision( string packageIdent )
	{
		return CloudDirectory.FindPackage( packageIdent )?.Revision;
	}

	/// <summary>
	/// Is this package installed in our cloud directory?
	/// </summary>
	public static bool IsCloudInstalled( string packageIdent )
	{
		return CloudDirectory.FindPackage( packageIdent ) != null;
	}

	/// <summary>
	/// Returns the local primary path if the revision observed before a download is still
	/// installed and its primary file is usable, even if a dependency is missing.
	/// </summary>
	public static string GetInstalledPrimaryPath( string packageIdent, Package.IRevision revision )
	{
		var package = CloudDirectory?.FindPackage( packageIdent );
		return revision is not null && ReferenceEquals( package?.Revision, revision ) ? LocalPrimaryPath( package ) : null;
	}

	static string LocalPrimaryPath( Package package )
	{
		var path = package?.PrimaryAsset;
		return !string.IsNullOrEmpty( path ) && CloudDirectory.HasPrimaryFile( path ) ? path : null;
	}

	/// <summary>
	/// Returns the local primary path for an immediate drag while checking its dependencies
	/// in the background. A missing primary takes the normal package download path.
	/// </summary>
	public static string GetCloudDragPath( string packageIdent )
	{
		var package = CloudDirectory.FindPackage( packageIdent );
		var path = LocalPrimaryPath( package );
		if ( path is null )
			return null;

		if ( checkingDragPackages.Add( package ) )
			_ = CheckDragPackage( package );

		return path;
	}

	static readonly HashSet<Package> checkingDragPackages = new( ReferenceEqualityComparer.Instance );

	static async Task CheckDragPackage( Package package )
	{
		try
		{
			await InstallAsync( package );
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, $"Failed to restore cloud files for {package.FullIdent}" );
		}
		finally
		{
			checkingDragPackages.Remove( package );
		}
	}

	/// <summary>
	/// Is a version this package installed in our cloud directory?
	/// </summary>
	public static bool IsCloudInstalled( Package package, bool exactVersion = false )
	{
		if ( package is null ) return false;
		if ( package.Org is null )
		{
			Log.Trace( $"{package.FullIdent} no org" );
			return false;
		}
		if ( !package.IsRemote )
		{
			Log.Trace( $"{package.FullIdent} not remote" );
			return false;
		}

		var local = CloudDirectory.FindPackage( package.FullIdent );
		if ( local is null )
		{
			Log.Trace( $"{package.FullIdent} wasn't found in CloudDirectory" );
			return false;
		}

		if ( exactVersion && package.Revision is not null && package.Revision.VersionId != local.Revision.VersionId )
		{
			Log.Trace( $"{package.Revision.VersionId} != {local.Revision.VersionId} version is different" );
			return false; // version is different
		}

		return true;
	}

	/// <summary>
	/// Get all packages in the download cache
	/// </summary>
	public static IReadOnlyCollection<Package> GetInstalledPackages()
	{
		return CloudDirectory.GetPackages();
	}

	/// <summary>
	/// Get all packages, referenced by assets in the current project, in the download cache
	/// </summary>
	public static IReadOnlyCollection<Package> GetReferencedPackages()
	{
		return CloudAsset.GetAssetReferences( true )
			.Select( CloudDirectory.FindPackage )
			.Where( p => p != null ).ToList();
	}

	/// <summary>
	/// Lists cloud files for a published package revision. If the package has no revision
	/// metadata, lists its installed revision. Local projects have no cloud file listing.
	/// </summary>
	public static IReadOnlyCollection<string> GetPackageFiles( Package package )
	{
		return CloudDirectory.GetPackageFiles( package );
	}

	/// <summary>
	/// Is this package type something we can install?
	/// </summary>
	public static bool CanCloudInstall( Package package )
	{
		if ( package.TypeName == "map" ) return false;
		if ( package.TypeName == "collection" ) return false;

		return true;
	}

	/// <summary>
	/// Initialize the files from the package manifest. Returns the manifest paths of the files that were written.
	/// </summary>
	internal static async Task<HashSet<string>> DownloadCloudFiles( Package package, Action<float> progress, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		// An offline fetch without a cached manifest can complete without providing a file list.
		if ( package.Revision.Manifest?.Files is not { } files )
			throw new AggregateException( $"Failed to install cloud files for {package.FullIdent}", new System.IO.InvalidDataException( "Package manifest or file list unavailable." ) );

		long totalSize = files.Sum( x => x.Size );
		long downloaded = 0;
		var written = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var failures = new List<Exception>();

		IToolsDll.Current?.RunEvent( "package.download.start", package, token );

		await files.ForEachTaskAsync( async ( e ) =>
		{
			if ( token.IsCancellationRequested ) return;

			try
			{
				if ( await DownloadFile( package, e, token ) )
					written.Add( e.Path );

				downloaded += e.Size;

				float frac = (float)((double)downloaded / (double)totalSize);
				progress?.Invoke( frac );
				IToolsDll.Current?.RunEvent( "package.download.update", package, frac );
			}
			catch ( Exception ex )
			{
				// Keep failures here: ForEachTaskAsync can discard completed faulted tasks.
				failures.Add( ex );
			}
		}, Package.MaxParallelDownloads );

		// Watchers are suppressed. Replace cached placeholders once all downloads have settled,
		// even on partial failure, since a retry skips files that already verified.
		foreach ( var path in written )
		{
			if ( path.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) )
				Material.ReloadTextureFile( path[..^2] );
		}

		token.ThrowIfCancellationRequested();
		if ( failures.Count > 0 )
			throw new AggregateException( $"Failed to install cloud files for {package.FullIdent}", failures );

		IToolsDll.Current?.RunEvent( "package.download.complete", package );
		return written;
	}

	internal static bool NeedsCloudFile( string ident, string path )
	{
		if ( path.TrimStart( '/' ).Equals( $"{ident}/thumb.png", StringComparison.OrdinalIgnoreCase ) )
			return false;

		if ( path.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) )
			return false;

		return !EngineFileSystem.CoreContent.FileExists( path );
	}

	static readonly Dictionary<string, TaskCompletionSource> activeCloudDownloads = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Download a manifest file into the cloud folder. False if it didn't need writing.
	/// </summary>
	static async Task<bool> DownloadFile( Package package, ManifestSchema.File entry, CancellationToken token )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !NeedsCloudFile( package.FullIdent, entry.Path ) )
			return false;

		// Identical files share a cache record. Wait for the previous writer's verification
		// or cleanup before claiming it, then check whether we still need to download.
		var path = entry.Path.NormalizeFilename( true );
		while ( activeCloudDownloads.TryGetValue( path, out var pending ) )
			await pending.Task.WaitAsync( token );

		token.ThrowIfCancellationRequested();
		var finished = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		activeCloudDownloads.Add( path, finished );
		try
		{
			return await EnsureCloudFileAsync( package, entry, token );
		}
		finally
		{
			activeCloudDownloads.Remove( path );
			finished.SetResult();
		}
	}

	static async Task<bool> EnsureCloudFileAsync( Package package, ManifestSchema.File entry, CancellationToken token )
	{
		if ( !CloudDirectory.AddFile( entry.Path, entry.Crc, entry.Size, package ) )
			return false; // unwanted - newer revision already registered

		var crc = Convert.ToUInt64( entry.Crc, 16 );
		if ( await CloudDirectory.IsFileCurrentAsync( entry.Path, crc, entry.Size, token ) )
			return false;

		// Hashing yields to other installs. Check that a newer package hasn't claimed this path.
		if ( !CloudDirectory.AddFile( entry.Path, entry.Crc, entry.Size, package ) )
			return false;

		CloudDirectory.TryGetFile( entry.Path, out var downloadRecord );
		CloudDirectory.InvalidateFileVerification( entry.Path );
		try
		{
			await WriteCloudFile( entry, token );
			var isCurrent = await CloudDirectory.IsFileCurrentAsync( entry.Path, crc, entry.Size, token );
			if ( !CloudDirectory.TryGetFile( entry.Path, out var currentRecord ) || !ReferenceEquals( downloadRecord, currentRecord ) )
				return false; // superseded during download or verification

			if ( !isCurrent )
				throw new System.IO.InvalidDataException( $"Downloaded cloud file doesn't match its manifest: {entry.Path}" );

			return true;
		}
		catch
		{
			CloudDirectory.ForgetFailedDownload( downloadRecord );
			throw;
		}
	}

	static async Task WriteCloudFile( ManifestSchema.File entry, CancellationToken token )
	{
		var targetFile = FileSystem.Cloud.GetFullPath( entry.Path );
		var targetPath = System.IO.Path.GetDirectoryName( entry.Path );
		FileSystem.Cloud.CreateDirectory( targetPath );

		if ( System.IO.File.Exists( targetFile ) )
		{
			System.IO.File.Delete( targetFile );
		}

		if ( entry.Size == 0 )
		{
			await System.IO.File.WriteAllTextAsync( targetFile, "" );
		}
		else
		{
			var url = $"{entry.Url}";
			if ( !await Sandbox.Utility.Web.DownloadFile( url, targetFile, token ) )
				throw new System.IO.IOException( $"Failed to download cloud file {entry.Path} from {url}" );
		}
	}
}

