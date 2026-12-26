using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;

namespace Editor;

public class CloudAsset
{
	internal record PendingInstall( string Ident, Package Installed )
	{
		public async Task<Package> ResolveAsync( bool partial )
		{
			if ( Installed is null )
				return await Package.FetchAsync( Ident, partial );

			// Don't resurrect a package that was removed or replaced while validating the batch.
			return ReferenceEquals( Installed, AssetSystem.CloudDirectory?.FindPackage( Ident ) ) ? Installed : null;
		}
	}

	internal static async Task<PendingInstall[]> GetPendingInstalls( IEnumerable<string> packages, CancellationToken token = default )
	{
		var checks = DeduplicateReferences( packages ).Select( async ident =>
		{
			token.ThrowIfCancellationRequested();
			if ( !Package.TryParseIdentParts( ident, out var parts ) || Project.FindByIdent( parts.org, parts.package ) is not null )
				return null;

			var name = Package.FormatIdent( parts.org, parts.package );
			if ( name == Game.Ident ) return null;

			var directory = AssetSystem.CloudDirectory;
			var installed = directory?.FindPackage( name );
			if ( installed is null || (parts.version is { } pin && installed.Revision.VersionId != pin) )
				return new PendingInstall( ident, null );

			// A matching or unpinned reference needs the installed manifest, even when files are missing.
			if ( await directory.ValidatePackageAsync( installed, token ) ) return null;
			return new PendingInstall( ident, installed );
		} );

		return (await Task.WhenAll( checks )).Where( x => x is not null ).ToArray();
	}

	/// <summary>
	/// Install a cloud asset by ident
	/// </summary>
	[ConCmd( "install", ConVarFlags.Protected )]
	public static async Task InstallSingle( string ident )
	{
		try
		{
			var asset = await AssetSystem.InstallAsync( ident );
			EditorUtility.InspectorObject = asset;
		}
		catch ( AggregateException ex )
		{
			Log.Warning( ex, $"Error installing package {ident}" );
		}
	}


	/// <summary>
	/// Some projects were saved with multiple references to different versions of the same
	/// package. Collapse references to one ident per package, ignoring case, so we only try to
	/// install each once - an unpinned reference is upgraded by a version-pinned one, and
	/// conflicting pins resolve to the newest version. Unparseable idents are dropped.
	/// </summary>
	internal static string[] DeduplicateReferences( IEnumerable<string> packages )
	{
		Dictionary<string, int?> versions = new( StringComparer.OrdinalIgnoreCase );
		foreach ( var ident in packages )
		{
			if ( !Package.TryParseIdentParts( ident, out var parts ) )
				continue;

			string fullIdent = Package.FormatIdent( parts.org, parts.package );
			var newVer = parts.version;

			if ( !versions.TryGetValue( fullIdent, out var existingVer ) || existingVer == null )
			{
				versions[fullIdent] = newVer;
				continue;
			}

			if ( newVer == null )
				continue;

			if ( existingVer != newVer )
			{
				// version conflict! choose newest
				var bestVer = Math.Max( newVer.Value, existingVer.Value );
				Log.Info( $"Found duplicate reference '{ident}' with conflicting versions (using: {bestVer})" );

				versions[fullIdent] = bestVer;
			}
		}

		return versions.Select( x => x.Value.HasValue ? $"{x.Key}#{x.Value}" : x.Key ).ToArray();
	}

	/// <summary>
	/// Install multiple packages, skipping what's already installed. Does progress window.
	/// </summary>
	public static async Task<bool> Install( string windowTitle, IEnumerable<string> packages )
	{
		var undownloaded = await GetPendingInstalls( packages );
		if ( undownloaded.Length == 0 ) return true;

		if ( Backend.Package is null )
		{
			Log.Warning( $"Unable to install cloud assets, backend not available." );
			return false;
		}

		using var progress = Application.Editor.ProgressSection();
		progress.Title = windowTitle;
		var cancel = progress.GetCancel();

		int total = undownloaded.Length;
		int i = 0;

		await undownloaded.ForEachTaskAsync( async pending =>
		{
			Package package = await pending.ResolveAsync( true );
			if ( package?.Revision is null )
				return;

			progress.Title = $"Installing '{package.Title}'";
			progress.TotalCount = total;
			progress.Current = ++i;

			Log.Info( $"Installing '{package.FullIdent}' (version: {package.Revision.VersionId})" );
			try
			{
				await AssetSystem.InstallAsync( package, false, null, cancel );
			}
			catch ( AggregateException ex )
			{
				Log.Warning( ex, $"Error installing package {pending.Ident}" );
			}

		}, token: cancel, maxRunning: 8 );


		return !cancel.IsCancellationRequested;
	}

	/// <summary>
	/// Install multiple packages, skipping what's already installed.
	/// </summary>
	public static async Task<bool> Install( IEnumerable<string> packages, CancellationToken token )
	{
		var undownloaded = await GetPendingInstalls( packages, token );
		if ( undownloaded.Length == 0 ) return true;

		if ( Backend.Package is null )
		{
			Log.Warning( $"Unable to install cloud assets, backend not available." );
			return false;
		}

		int total = undownloaded.Length;
		int installed = 0;

		Log.Info( $"Installing {total:n0} missing cloud assets.." );

		await undownloaded.ForEachTaskAsync( async pending =>
		{
			try
			{
				Package package = await pending.ResolveAsync( false );
				if ( package == null )
					return;

				await AssetSystem.InstallAsync( package, false, null, token );

				Log.Info( $"[{Interlocked.Increment( ref installed )}/{total}] '{pending.Ident}' installed." );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error installing package {pending.Ident}" );
			}
		}, token: token, maxRunning: 8 );

		return !token.IsCancellationRequested;
	}

	internal static async Task AddNewServerPackages()
	{
		// find out what stuff we're referencing in the project that's not already a part of the published project (a NEW package)
		// add these to our ServerPackages string table so connecting clients know to fetch these

		if ( IGameInstance.Current is null )
			return;

		var sw = System.Diagnostics.Stopwatch.StartNew();

		HashSet<string> filesInManifest = new( StringComparer.OrdinalIgnoreCase );

		var gamePackage = await Package.FetchAsync( IGameInstance.Current.Package.GetVersionedIdent(), false );
		if ( gamePackage is not null && gamePackage.Revision is not null )
		{
			await gamePackage.Revision.DownloadManifestAsync();

			foreach ( var file in gamePackage.Revision.Manifest.Files )
			{
				filesInManifest.Add( file.Path );
			}
		}

		var packages = GetAssetReferences( true );

		int count = 0;
		foreach ( var ident in packages )
		{
			if ( !Package.TryParseIdentParts( ident, out var parts ) )
				continue;

			var localProject = Project.FindByIdent( parts.org, parts.package );
			if ( localProject is not null && (localProject == Project.Current || localProject.Config.Type is "addon" or "mount") )
				continue;

			var package = localProject?.Package
				?? AssetSystem.CloudDirectory.FindPackage( Package.FormatIdent( parts.org, parts.package ) );
			if ( package is null )
				continue;

			string filepath = package.PrimaryAsset;
			if ( string.IsNullOrEmpty( filepath ) )
				continue;

			if ( !filepath.EndsWith( "_c" ) )
				filepath += "_c";

			if ( !filesInManifest.Contains( filepath ) )
			{
				ServerPackages.Current.AddRequirement( package );
				count++;
			}
		}

		Log.Info( $"Added new {count} cloud reference(s) to ServerPackage table.. (took {sw.Elapsed.TotalSeconds:0.000}s)" );
	}

	/// <summary>
	/// Gets all cloud packages referenced from assets
	/// </summary>
	public static HashSet<string> GetAssetReferences( bool currentProjectOnly )
	{
		return new HashSet<string>( GetAssetReferenceSources( currentProjectOnly ).Keys, StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Gets all referenced cloud assets and all local assets that reference them
	/// </summary>
	public static Dictionary<string, List<Asset>> GetAssetReferenceSources( bool currentProjectOnly )
	{
		string projectPath = Project.Current.GetAssetsPath().Replace( '\\', '/' );
		var references = new Dictionary<string, List<Asset>>( StringComparer.OrdinalIgnoreCase );
		var seen = new Dictionary<string, HashSet<Asset>>( StringComparer.OrdinalIgnoreCase );

		void AddReference( string packageIdent, Asset asset )
		{
			if ( string.IsNullOrWhiteSpace( packageIdent ) )
				return;

			if ( !references.TryGetValue( packageIdent, out var sources ) )
			{
				sources = new List<Asset>();
				references[packageIdent] = sources;
				seen[packageIdent] = new HashSet<Asset>();
			}

			// A single asset can list the same package more than once, prevent duplicates
			if ( seen[packageIdent].Add( asset ) )
				sources.Add( asset );
		}

		HashSet<string> validAssetPaths = null;
		if ( currentProjectOnly )
		{
			validAssetPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

			// Include current project
			validAssetPaths.Add( projectPath );
		}

		// Most resources don't change between sessions, so this only has to stat them, see GetCachedReferences
		var cacheStore = FileSystem.ProjectTemporary;
		LoadReferenceCache( cacheStore );
		var scannedFiles = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		var gr = AssetSystem.All.Where( x => x.AssetType.IsGameResource && (!currentProjectOnly || validAssetPaths.Any( path => x.AbsolutePath.StartsWith( path, StringComparison.OrdinalIgnoreCase ) )) );
		foreach ( var r in gr )
		{
			foreach ( var packageIdent in GetGameResourceReferences( r, scannedFiles ) )
			{
				AddReference( packageIdent, r );
			}
		}

		SaveReferenceCache( cacheStore, scannedFiles );

		var nativeResources = AssetSystem.All.Where( x => !x.AssetType.IsGameResource && (!currentProjectOnly || validAssetPaths.Any( path => x.AbsolutePath.StartsWith( path, StringComparison.OrdinalIgnoreCase ) )) ).ToArray();
		foreach ( var r in nativeResources )
		{
			// Not Publishing: that creates and keeps default settings for every asset without any, which never have references
			var config = r?.GetPublishSettings( false )?.ProjectConfig;
			if ( config is null ) continue;

			if ( config.EditorReferences is not null )
			{
				foreach ( var packageIdent in config.EditorReferences )
				{
					AddReference( packageIdent, r );
				}
			}

			if ( config.DistinctPackageReferences is not null )
			{
				foreach ( var packageIdent in config.DistinctPackageReferences )
				{
					AddReference( packageIdent, r );
				}
			}
		}

		return references;
	}

	internal readonly record struct CachedReferences( DateTime WriteTime, long Length, string[] Packages );

	/// <summary>
	/// Parsed <c>__references</c> per resource file, so repeated scans only re-read files that changed.
	/// Saved to the project's .sbox folder so the scan on startup doesn't open every resource again.
	/// </summary>
	static readonly ConcurrentDictionary<string, CachedReferences> _referenceCache = new( StringComparer.OrdinalIgnoreCase );

	const string ReferenceCacheFile = "cloud_references.json";

	/// <summary>
	/// The store <see cref="_referenceCache"/> was loaded from. A different one means another project was opened.
	/// </summary>
	static BaseFileSystem _referenceCacheStore;

	/// <summary>
	/// <see cref="_referenceCache"/> differs from what's saved in <see cref="_referenceCacheStore"/>.
	/// </summary>
	static bool _referenceCacheDirty;

	internal static void LoadReferenceCache( BaseFileSystem store )
	{
		if ( store == _referenceCacheStore )
			return;

		_referenceCacheStore = store;
		_referenceCache.Clear();
		_referenceCacheDirty = false;

		var saved = store?.ReadJsonOrDefault<Dictionary<string, CachedReferences>>( ReferenceCacheFile );
		if ( saved is null )
			return;

		foreach ( var (file, entry) in saved )
		{
			if ( entry.Packages is not null )
				_referenceCache[file] = entry;
		}
	}

	/// <summary>
	/// Forget files the scan no longer saw (deleted, moved, or not in the project anymore) and save if anything changed.
	/// </summary>
	internal static void SaveReferenceCache( BaseFileSystem store, HashSet<string> scannedFiles )
	{
		foreach ( var file in _referenceCache.Keys )
		{
			if ( !scannedFiles.Contains( file ) && _referenceCache.TryRemove( file, out _ ) )
				_referenceCacheDirty = true;
		}

		if ( !_referenceCacheDirty || store is null )
			return;

		try
		{
			store.WriteJson( ReferenceCacheFile, _referenceCache );
			_referenceCacheDirty = false;
		}
		catch ( Exception e )
		{
			// Not fatal, the next scan reads the resources again
			Log.Warning( e, $"Couldn't save cloud reference cache: {e.Message}" );
		}
	}

	static string[] GetGameResourceReferences( Asset asset, HashSet<string> scannedFiles )
	{
		// Same file ReadJson reads: source if present, compiled otherwise
		var file = asset.GetSourceFile( true );
		if ( string.IsNullOrWhiteSpace( file ) )
			file = asset.GetCompiledFile( true );

		if ( string.IsNullOrWhiteSpace( file ) )
			return [];

		scannedFiles.Add( file );
		return GetCachedReferences( file, asset.ReadJson );
	}

	/// <summary>
	/// The top level <c>__references</c> of a resource's json, re-read only when the file's write time or
	/// length changes. Length catches two saves landing on the same write time.
	/// </summary>
	internal static string[] GetCachedReferences( string file, Func<string> readJson )
	{
		var info = new FileInfo( file );
		var writeTime = info.Exists ? info.LastWriteTimeUtc : default;
		var length = info.Exists ? info.Length : 0;

		if ( _referenceCache.TryGetValue( file, out var cached ) && cached.WriteTime == writeTime && cached.Length == length )
			return cached.Packages;

		string[] packages = [];
		try
		{
			var json = readJson();
			if ( !string.IsNullOrWhiteSpace( json ) && JsonNode.Parse( json ) is JsonObject jso && jso["__references"] is JsonArray refs )
			{
				packages = refs.Select( x => x?.ToString() ).ToArray();
			}
		}
		catch ( Exception e )
		{
			// Cached below, so this only fires again once the file changes
			Log.Warning( e, $"Couldn't read cloud references from {file}: {e.Message}" );
		}

		_referenceCache[file] = new CachedReferences( writeTime, length, packages );
		_referenceCacheDirty = true;
		return packages;
	}
}
