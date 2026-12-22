using Sandbox.ContentBuild;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Editor;

/// <summary>
/// Resolves cloud references into read-only build mounts for the CLI and editor.
/// </summary>
internal static class ContentCloudAssets
{
	static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 512 };

	readonly record struct Reference( string Ident, bool Runtime );
	sealed record SourceReferences( long Size, long WriteTime, Reference[] References );
	sealed record CachedFile( string Path, long Size, ulong Crc, long? LastWriteTimeUtcTicks = null );
	sealed record CachedMount( string[] References, bool Pinned, CachedFile[] Files, string[] RuntimeFiles );

	internal static async Task Fetch( IReadOnlyList<ContentRoot> roots, string selection = null, Action<ContentRoot, Exception> onRootError = null, CancellationToken token = default )
	{
		var packages = new Dictionary<string, Task<Package>>( StringComparer.OrdinalIgnoreCase );
		using var packageSlots = new SemaphoreSlim( 8 );

		foreach ( var root in roots )
		{
			if ( root.CloudAssetsDirectory is null ) continue;
			token.ThrowIfCancellationRequested();
			var required = selection is null || ContentRoots.IntersectsSelection( root, selection );
			if ( !required && Directory.Exists( root.CloudAssetsDirectory ) && File.Exists( root.CloudRuntimeManifest ) ) continue;
			try
			{
				await PrepareRoot( root );
			}
			catch ( Exception e ) when ( onRootError is not null && e is not OperationCanceledException )
			{
				onRootError( root, e );
			}
			catch ( Exception e ) when ( !required && (e is IOException or HttpRequestException or InvalidDataException) )
			{
				Log.Warning( $"Could not prepare cloud assets for unselected root {root.Mod}: {e.Message}" );
			}
		}

		async Task PrepareRoot( ContentRoot root )
		{
			var declared = await Task.Run( () => References( root, token ), token );
			var keys = declared.Select( x => $"{x.Runtime}:{x.Ident.ToLowerInvariant()}" ).Distinct().Order( StringComparer.Ordinal ).ToArray();
			var cachePath = Path.Combine( root.StateDirectory, "cloud-cache.json" );
			var cached = ReadCache( cachePath, keys );
			if ( cached is { Pinned: true } && await UseCache( root, cachePath, cached, token ) ) return;

			try
			{
				await FetchRoot( root, declared, keys, cachePath, cached?.Files );
			}
			catch ( Exception e ) when ( e is IOException or HttpRequestException or InvalidDataException )
			{
				if ( !await UseCache( root, cachePath, cached, token ) ) throw;
				Log.Warning( $"Cloud refresh failed for {root.Mod}. Using its verified cache: {e.Message}" );
			}
		}

		async Task FetchRoot( ContentRoot root, Reference[] declared, string[] keys, string cachePath, CachedFile[] previousFiles )
		{
			var direct = Pins( declared );
			var runtime = Pins( declared.Where( reference => reference.Runtime ) );
			foreach ( var (name, pin) in runtime )
			{
				if ( pin.Contains( '#' ) ) direct[name] = pin;
			}

			var references = direct.Select( x => new Reference( x.Value, runtime.ContainsKey( x.Key ) ) ).ToArray();
			var seen = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
			while ( references.Length > 0 )
			{
				var batch = new List<(Task<Package> Package, bool Runtime)>();
				foreach ( var (ident, ship) in references )
				{
					if ( !Package.TryParseIdentParts( ident, out var parts ) || string.Equals( parts.org, "local", StringComparison.OrdinalIgnoreCase ) ) continue;
					var reference = parts.version is null && direct.TryGetValue( Package.FormatIdent( parts.org, parts.package ), out var pinned ) ? pinned : ident;
					if ( seen.TryGetValue( reference, out var previous ) && (previous || !ship) ) continue;
					seen[reference] = ship;
					if ( !packages.TryGetValue( reference, out var package ) )
						packages.Add( reference, package = FetchPackage( reference, packageSlots, token ) );
					batch.Add( (package, ship) );
				}

				await Task.WhenAll( batch.Select( x => x.Package ) );
				references = batch.SelectMany( x => x.Package.Result.EnumerateInstallDependencies().Select( ident => new Reference( ident, x.Runtime ) ) ).ToArray();
			}

			var files = new Dictionary<string, ManifestSchema.File>( StringComparer.OrdinalIgnoreCase );
			var runtimeFiles = new List<string>();
			var ordered = seen.Select( x => (Package: packages[x.Key].Result, Runtime: x.Value) )
				.OrderByDescending( x => x.Runtime ).ThenByDescending( x => x.Package.Revision.Created )
				.ThenBy( x => x.Package.FullIdent, StringComparer.OrdinalIgnoreCase ).ThenByDescending( x => x.Package.Revision.VersionId );
			foreach ( var (package, ship) in ordered )
			{
				foreach ( var entry in package.Revision.Manifest.Files ?? [] )
				{
					if ( CloudPath( entry.Path ) is not { } path || string.Equals( path, $"{package.FullIdent}/thumb.png", StringComparison.OrdinalIgnoreCase ) )
						continue;
					// Package manifests can include editable sources alongside runtime files.
					if ( files.TryAdd( path, entry ) && ship && ContentRoots.IsRuntimeFile( path ) )
						runtimeFiles.Add( path );
				}
			}

			if ( files.Count > 0 ) Log.Info( $"Preparing {files.Count} cloud files from {seen.Count} package revisions for {root.Mod} ({runtimeFiles.Count} runtime files)" );
			var cachedFiles = await UpdateMount( root.CloudAssetsDirectory, files, previousFiles, token );
			await WriteManifest( cachePath, new CachedMount( keys, seen.Keys.All( x => x.Contains( '#' ) ), cachedFiles, [.. runtimeFiles] ), token );
			await WriteManifest( root.CloudRuntimeManifest, runtimeFiles, token );
		}

		static Dictionary<string, string> Pins( IEnumerable<Reference> references ) =>
			CloudAsset.DeduplicateReferences( references.Select( x => x.Ident ) ).ToDictionary( ident => ident.Split( '#' )[0], StringComparer.OrdinalIgnoreCase );

	}

	static CachedMount ReadCache( string path, string[] keys )
	{
		if ( !File.Exists( path ) ) return null;
		try
		{
			var cached = JsonSerializer.Deserialize<CachedMount>( File.ReadAllText( path ) );
			return cached?.References is { } references && keys.SequenceEqual( references ) ? cached : null;
		}
		catch ( JsonException ) { return null; }
	}

	static async Task<bool> UseCache( ContentRoot root, string cachePath, CachedMount cached, CancellationToken token )
	{
		if ( cached?.Files is null || cached.RuntimeFiles is null ) return false;
		CachedFile[] updated = null;
		for ( var i = 0; i < cached.Files.Length; i++ )
		{
			token.ThrowIfCancellationRequested();
			var file = cached.Files[i];
			if ( CloudPath( file?.Path ) is not { } path || path != file.Path ) return false;
			if ( await VerifiedWriteTime( Path.Combine( root.CloudAssetsDirectory, path ), file.Size, file.Crc, file.LastWriteTimeUtcTicks ) is not { } time ) return false;
			if ( time == file.LastWriteTimeUtcTicks ) continue;

			updated ??= (CachedFile[])cached.Files.Clone();
			updated[i] = file with { LastWriteTimeUtcTicks = time };
		}
		PruneMount( root.CloudAssetsDirectory, cached.Files.Select( x => x.Path ).ToHashSet( StringComparer.OrdinalIgnoreCase ) );
		if ( updated is not null ) await WriteManifest( cachePath, cached with { Files = updated }, token );
		await WriteManifest( root.CloudRuntimeManifest, cached.RuntimeFiles, token );
		return true;
	}

	static async Task WriteManifest<T>( string path, T data, CancellationToken token )
	{
		var temporary = path + ".tmp";
		try
		{
			await File.WriteAllTextAsync( temporary, JsonSerializer.Serialize( data ), token );
			File.Move( temporary, path, overwrite: true );
		}
		finally
		{
			File.Delete( temporary );
		}
	}

	static bool IsRemote( string ident ) =>
		Package.TryParseIdentParts( ident, out var parts ) && !string.Equals( parts.org, "local", StringComparison.OrdinalIgnoreCase );

	static async Task<Package> FetchPackage( string ident, SemaphoreSlim slots, CancellationToken token )
	{
		await slots.WaitAsync( token );
		try
		{
			Package.TryParseIdentParts( ident, out var parts );
			var package = await Package.FetchAsync( ident, partial: false ).WaitAsync( token );
			if ( package?.Revision is not { } revision || (parts.version is { } pin && revision.VersionId != pin) )
				throw new IOException( $"Could not resolve cloud package revision {ident}" );

			await revision.DownloadManifestAsync( token ).WaitAsync( token );
			if ( revision.Manifest is null || (revision.FileCount > 0 && revision.Manifest.Files is null) )
				throw new IOException( $"Could not download the manifest for {ident}" );

			return package;
		}
		finally
		{
			slots.Release();
		}
	}

	// The directory listing already gives us size and write time. Remember negative results too:
	// most sources have no cloud references, but any extension can contain a game resource.
	static async Task<Reference[]> References( ContentRoot root, CancellationToken token )
	{
		if ( !Directory.Exists( root.Path ) ) return [];

		var cachePath = Path.Combine( root.StateDirectory, "cloud-references.json" );
		Dictionary<string, SourceReferences> previous = null;
		if ( File.Exists( cachePath ) )
		{
			try
			{
				previous = JsonSerializer.Deserialize<Dictionary<string, SourceReferences>>( File.ReadAllText( cachePath ) );
			}
			catch ( JsonException ) { } // Rebuild a damaged index from the sources.
		}

		var sources = new Dictionary<string, SourceReferences>();
		var references = new List<Reference>();
		var changed = false;
		var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
		foreach ( var file in new DirectoryInfo( root.Path ).EnumerateFiles( "*", options ) )
		{
			token.ThrowIfCancellationRequested();
			if ( ContentRoots.IsRuntimeFile( file.Name ) ) continue;
			var relative = Path.GetRelativePath( root.Path, file.FullName );
			var source = previous?.GetValueOrDefault( relative );
			if ( source?.References is null || source.Size != file.Length || source.WriteTime != file.LastWriteTimeUtc.Ticks )
			{
				source = new( file.Length, file.LastWriteTimeUtc.Ticks, SourceDependencies( file.FullName ).ToArray() );
				changed = true;
			}
			sources.Add( relative, source );
			references.AddRange( source.References );
		}

		if ( changed || sources.Count != previous?.Count )
		{
			Directory.CreateDirectory( root.StateDirectory );
			await WriteManifest( cachePath, sources, token );
		}

		foreach ( var project in Directory.EnumerateFiles( Path.GetDirectoryName( root.Path ), "*.sbproj" ) )
		{
			using var doc = ReadJson( project );
			if ( doc is not null ) references.AddRange( ConfigReferences( doc.RootElement ) );
		}
		return references.Where( reference => IsRemote( reference.Ident ) ).ToArray();
	}

	static IEnumerable<Reference> SourceDependencies( string path )
	{
		using var doc = ReadJson( path );
		if ( doc is null ) yield break;

		var json = doc.RootElement;
		foreach ( var ident in StringArray( json, "__references" ) ) yield return new Reference( ident, Runtime: true );

		if ( path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase )
			&& json.TryGetProperty( "publish", out var publish ) && publish.ValueKind == JsonValueKind.Object
			&& publish.TryGetProperty( "ProjectConfig", out var config ) && config.ValueKind == JsonValueKind.Object )
		{
			foreach ( var ident in ConfigReferences( config ) ) yield return ident;
		}
	}

	static IEnumerable<Reference> ConfigReferences( JsonElement json ) =>
		StringArray( json, "EditorReferences" ).Select( ident => new Reference( ident, Runtime: false ) )
			.Concat( StringArray( json, "PackageReferences" ).Select( ident => new Reference( ident, Runtime: true ) ) );

	static IEnumerable<string> StringArray( JsonElement json, string name )
	{
		if ( !json.TryGetProperty( name, out var values ) || values.ValueKind != JsonValueKind.Array ) yield break;
		foreach ( var value in values.EnumerateArray() )
		{
			if ( value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } ident ) yield return ident;
		}
	}

	/// <summary>
	/// Game resource sources are JSON and use arbitrary extensions. Skip binary and native sources before parsing.
	/// </summary>
	static JsonDocument ReadJson( string path )
	{
		using var reader = new StreamReader( path );
		while ( reader.Peek() is ' ' or '\t' or '\r' or '\n' ) reader.Read();
		if ( reader.Peek() is not ('{' or '/') ) return null;

		try
		{
			var document = JsonDocument.Parse( reader.ReadToEnd(), JsonOptions );
			if ( document.RootElement.ValueKind == JsonValueKind.Object ) return document;
			document.Dispose();
		}
		catch ( JsonException ) { } // The type's compiler reports invalid source in the content build.
		return null;
	}

	static string CloudPath( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		var normalized = path.NormalizeFilename( false ).TrimStart( '/' );
		if ( !AssetDownloadCache.IsLegalDownload( normalized ) ) return null;
		if ( normalized.Split( '/' ).Any( part => part.Length == 0 || part[0] == '.' || part.EndsWith( '.' ) || part.EndsWith( ' ' )
			|| part.IndexOfAny( Path.GetInvalidFileNameChars() ) >= 0 ) )
			return null;
		return normalized;
	}

	/// <summary>
	/// Reuse verified local files, publish downloads atomically, and remove files outside the resolved manifests
	/// so a removed reference cannot survive as an input to a later build.
	/// </summary>
	static async Task<CachedFile[]> UpdateMount( string directory, Dictionary<string, ManifestSchema.File> files, CachedFile[] previousFiles, CancellationToken cancellationToken )
	{
		Directory.CreateDirectory( directory );
		var staging = Path.Combine( directory, ".downloads" );
		var previous = new Dictionary<string, CachedFile>( StringComparer.OrdinalIgnoreCase );
		foreach ( var file in previousFiles ?? [] )
		{
			if ( file?.Path is { } path ) previous[path] = file;
		}
		var prepared = new ConcurrentBag<(CachedFile File, string Temporary)>();
		try
		{
			await Parallel.ForEachAsync( files, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken }, async ( file, token ) =>
			{
				var (relative, entry) = file;
				var target = Path.Combine( directory, relative );
				var crc = ParseCrc( relative, entry.Crc );
				var writeTime = previous.TryGetValue( relative, out var old ) && old.Crc == crc && old.Size == entry.Size ? old.LastWriteTimeUtcTicks : null;
				if ( await VerifiedWriteTime( target, entry.Size, crc, writeTime ) is { } time )
				{
					prepared.Add( (new( relative, entry.Size, crc, time ), null) );
					return;
				}

				var temporary = Path.Combine( staging, relative );
				Directory.CreateDirectory( Path.GetDirectoryName( temporary ) );
				if ( entry.Size == 0 )
					await File.WriteAllBytesAsync( temporary, [], token );
				else if ( !await Sandbox.Utility.Web.DownloadFile( entry.Url, temporary, token ) )
					throw new IOException( $"Could not download cloud asset {relative}" );

				if ( await VerifiedWriteTime( temporary, entry.Size, crc ) is not { } downloadedTime )
					throw new InvalidDataException( $"Downloaded cloud asset {relative} does not match its manifest" );
				prepared.Add( (new( relative, entry.Size, crc, downloadedTime ), temporary) );
			} );

			// Keep the previous files until every download is verified.
			cancellationToken.ThrowIfCancellationRequested();
			foreach ( var (file, temporary) in prepared )
			{
				if ( temporary is null ) continue;
				var target = Path.Combine( directory, file.Path );
				Directory.CreateDirectory( Path.GetDirectoryName( target ) );
				File.Move( temporary, target, overwrite: true );
			}
		}
		finally
		{
			if ( Directory.Exists( staging ) ) Directory.Delete( staging, true );
		}
		PruneMount( directory, files.Keys.ToHashSet( StringComparer.OrdinalIgnoreCase ) );
		return prepared.Select( x => x.File ).OrderBy( x => x.Path, StringComparer.Ordinal ).ToArray();
	}

	static void PruneMount( string directory, IReadOnlySet<string> files )
	{
		Directory.CreateDirectory( directory );
		var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
		foreach ( var path in Directory.EnumerateFiles( directory, "*", options ) )
		{
			if ( !files.Contains( Path.GetRelativePath( directory, path ).Replace( '\\', '/' ) ) )
				File.Delete( path );
		}
	}

	static ulong ParseCrc( string path, string crc ) => ulong.TryParse( crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value )
		? value
		: throw new InvalidDataException( $"Cloud asset {path} has an invalid CRC in its manifest" );

	static async Task<long?> VerifiedWriteTime( string path, long size, ulong crc, long? previousWriteTime = null )
	{
		var info = new FileInfo( path );
		if ( !info.Exists || info.Length != size ) return null;
		var writeTime = info.LastWriteTimeUtc.Ticks;
		if ( writeTime == previousWriteTime ) return writeTime;

		using var stream = info.OpenRead();
		if ( await Sandbox.Utility.Crc64.FromStreamAsync( stream ) != crc ) return null;
		info.Refresh();
		return info.Exists && info.Length == size && info.LastWriteTimeUtc.Ticks == writeTime ? writeTime : null;
	}
}
