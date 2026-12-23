using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Downloads the <see cref="RemoteDeps"/> releases for the platform being built. Each one
/// records the tag it came from, so only a changed version is fetched again.
/// </summary>
/// <param name="dependencies">What to restore; every dependency when null.</param>
internal class DownloadThirdParty( bool force = false, RemoteDeps.Dep[] dependencies = null )
{
	private const string Repo = "Facepunch/sbox-thirdparty";
	private const int MaxDownloadAttempts = 5;

	/// <summary>
	/// Restores only <see cref="RemoteDeps.DotnetRuntime"/>: what a build that compiles or runs managed
	/// code needs, where the rest is for the native build alone. <paramref name="withCompiler"/> adds its
	/// <see cref="RemoteDeps.DotnetCrossgen2"/> and <see cref="RemoteDeps.DotnetRuntimeLinux"/> where it has them, for a build
	/// that makes ReadyToRun images.
	/// </summary>
	internal static ExitCode RestoreRuntime( bool withCompiler = false ) => new DownloadThirdParty( dependencies: withCompiler
		? [RemoteDeps.DotnetRuntime, RemoteDeps.DotnetCrossgen2, RemoteDeps.DotnetRuntimeLinux]
		: [RemoteDeps.DotnetRuntime] ).Run();

	/// <summary>
	/// Where <paramref name="dep"/> is installed.
	/// </summary>
	internal static string InstalledDir( RemoteDeps.Dep dep ) => Absolute( dep.Dir );

	internal ExitCode Run() => BuildDisplay.Run( dependencies is null ? "Restore third-party dependencies" : $"Restore {string.Join( ", ", dependencies.Select( d => d.Key ) )}", Restore );

	/// <summary>
	/// src/, which dependency paths are relative to. Not <see cref="Paths.SrcDir"/>: a public
	/// distribution has no src/, and restores the runtime all the same. SboxBuild runs from the
	/// repository root.
	/// </summary>
	private static string SrcDir => Path.Combine( Directory.GetCurrentDirectory(), "src" );

	private static string Absolute( string srcRelative ) => Path.GetFullPath( Path.Combine( SrcDir, srcRelative ) );

	/// <summary>
	/// Held while a restore checks and installs, so two in one checkout (a git hook and a build, an IDE and the command line)
	/// take turns: the second finds what the first installed current. In game/bin, which every checkout has and git ignores.
	/// </summary>
	private static string LockPath => Path.Combine( Directory.GetCurrentDirectory(), "game", "bin", ".sbox-thirdparty.lock" );

	private ExitCode Restore()
	{
		try
		{
			using var held = TreeInstall.Lock( LockPath, TimeSpan.FromMinutes( 15 ),
				() => Log.Info( "Another restore of the third-party dependencies is running in this checkout; waiting for it to finish..." ) );
			return RestoreLocked();
		}
		catch ( TimeoutException e )
		{
			Log.Error( $"{e.Message}: another restore of the third-party dependencies never finished. Stop it, or the process holding {LockPath}, and build again." );
			return ExitCode.Failure;
		}
	}

	private ExitCode RestoreLocked()
	{
		var platform = NativePlatform.Current.DirectoryName;
		var skipped = 0;
		var pending = new List<(RemoteDeps.Dep Dep, string TargetDir, string Marker, string Stamp)>();

		var selected = (dependencies ?? RemoteDeps.All).Where( dep => dep.SupportsPlatform( platform ) ).ToArray();
		BuildDisplay.Status( $"Checking {selected.Length} dependencies ({platform})" );

		foreach ( var dep in selected )
		{
			var targetDir = Absolute( dep.Dir );

			// Per dependency, not per directory: several share game/bin. The platform is
			// in the stamp because a dependency's headers can differ between platforms. An
			// exact tree's marker sits beside it, since the tree is all the release's.
			var marker = dep.ExactTree is null
				? Path.Combine( targetDir, $".sbox-thirdparty-{dep.Key}" )
				: Path.Combine( Path.GetDirectoryName( targetDir ), $".sbox-thirdparty-{dep.Key}" );
			var stamp = $"{dep.Tag} {platform} r{dep.Rebuild}";

			if ( !force && IsCurrent( marker, stamp ) )
			{
				Log.Detail( $"{dep.Label} ({platform}) is already current." );
				skipped++;
				continue;
			}

			pending.Add( (dep, targetDir, marker, stamp) );
		}

		var fetched = new Fetched[pending.Count];

		try
		{
			using var httpClient = CreateHttpClient();

			// Downloading and extracting is network and decompression into a folder of its own, so the
			// dependencies do it side by side; a clean checkout fetches all of them. Installing writes into
			// shared folders like game/bin, so that stays one at a time and in order.
			var done = 0;
			BuildDisplay.Status( $"Downloading {pending.Count} dependencies ({platform})" );
			Parallel.For( 0, pending.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
			{
				Log.Detail( $"Downloading {pending[i].Dep.Label} ({platform})..." );
				fetched[i] = Prepare( httpClient, pending[i].Dep, platform );

				var count = Interlocked.Increment( ref done );
				BuildDisplay.Progress( count, pending.Count, $"{count}/{pending.Count} downloaded and extracted" );
			} );

			if ( fetched.Any( f => f is null ) )
				return ExitCode.Failure;

			for ( var i = 0; i < pending.Count; i++ )
			{
				var (dep, targetDir, marker, stamp) = pending[i];
				BuildDisplay.Status( $"Installing {dep.Label} ({platform})" );
				BuildDisplay.Progress( i, pending.Count, $"{i}/{pending.Count} installed" );

				// An install that stops halfway must not leave the old marker vouching for it.
				if ( File.Exists( marker ) ) File.Delete( marker );
				var written = Install( dep, platform, targetDir, fetched[i].Extracted );
				WriteMarker( marker, stamp, written );
			}
		}
		catch ( Exception ex )
		{
			Log.Error( $"Third party download failed with error: {ex}" );
			return ExitCode.Failure;
		}
		finally
		{
			foreach ( var f in fetched )
			{
				try
				{
					if ( f is not null && Directory.Exists( f.TempRoot ) )
						Directory.Delete( f.TempRoot, recursive: true );
				}
				catch ( IOException )
				{
					// A leftover temp directory is not worth failing the build over.
				}
			}
		}

		Log.Summary( $"Third party dependencies up to date ({pending.Count} downloaded, {skipped} already current)." );
		return ExitCode.Success;
	}

	/// <summary>
	/// True when the stamp matches and every file the release placed is still on disk. The
	/// file list is the point: several dependencies copy runtime binaries into game/bin, where
	/// a clean or a stray delete can remove them while this marker survives, and trusting the
	/// stamp alone then ships a build that silently loads nothing.
	/// </summary>
	private static bool IsCurrent( string marker, string stamp )
	{
		if ( !File.Exists( marker ) )
			return false;

		var lines = File.ReadAllLines( marker );

		// Markers written before the file list existed cannot be verified, so fetch once more.
		if ( lines.Length < 2 || lines[0].Trim() != stamp )
			return false;

		return lines.Skip( 1 )
			.Where( line => !string.IsNullOrWhiteSpace( line ) )
			.All( line => File.Exists( Absolute( line.Trim() ) ) );
	}

	private static void WriteMarker( string marker, string stamp, List<string> written )
	{
		var manifest = written
			.Select( f => Path.GetRelativePath( SrcDir, f ).Replace( '\\', '/' ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.Order( StringComparer.OrdinalIgnoreCase );

		// Beside it, then renamed over it once closed: a process killed while writing can't leave a marker whose stamp vouches
		// for the part of the file list it got to
		var temporary = $"{marker}.{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllLines( temporary, manifest.Prepend( stamp ) );
			File.Move( temporary, marker, overwrite: true );
		}
		finally
		{
			if ( File.Exists( temporary ) ) File.Delete( temporary );
		}
	}

	/// <summary>A dependency downloaded and extracted into a temporary folder, ready to install.</summary>
	private sealed record Fetched( string TempRoot, string Extracted );

	/// <summary>Downloads and extracts a dependency into a temporary folder of its own. Null on failure.</summary>
	private static Fetched Prepare( HttpClient httpClient, RemoteDeps.Dep dep, string platform )
	{
		platform = dep.AssetPlatform ?? platform;

		// The packaging action archives Windows as .zip and everything else as .tar.gz.
		var isZip = platform == "win64";
		var asset = $"{dep.Name}-{dep.Version}-{platform}{(dep.AssetSuffix is null ? "" : $"-{dep.AssetSuffix}")}.{(isZip ? "zip" : "tar.gz")}";

		// releases/download is served by the CDN: no API call, so nothing counts against the
		// rate limit, and the URL needs no lookup. The API asset id is the fallback, for a
		// private repo where that URL 404s.
		var cdnUrl = $"https://github.com/{Repo}/releases/download/{dep.Tag}/{asset}";

		// If OSX, then use this
		var temp = NativePlatform.Current.IsOsx ? Absolute( "obj" ) : Path.GetTempPath();
		var tempRoot = Path.Combine( temp, $"sbox-thirdparty-{Guid.NewGuid():N}" );
		var archive = Path.Combine( tempRoot, asset );
		var extracted = Path.Combine( tempRoot, "extracted" );
		var fetched = new Fetched( tempRoot, extracted );

		Directory.CreateDirectory( tempRoot );

		if ( !Download( httpClient, cdnUrl, archive ) )
		{
			Log.Detail( $"CDN download unavailable for {asset}; trying the GitHub release API." );
			var apiUrl = ResolveAssetUrl( httpClient, dep.Tag, asset );

			if ( apiUrl is null || !Download( httpClient, apiUrl, archive ) )
			{
				Log.Error( $"Unable to download {asset} from {Repo}. Has its workflow published {dep.Tag}?" );
				Directory.Delete( tempRoot, recursive: true );
				return null;
			}
		}

		try
		{
			Directory.CreateDirectory( extracted );

			if ( isZip )
			{
				ZipFile.ExtractToDirectory( archive, extracted, overwriteFiles: true );
			}
			else
			{
				using var file = File.OpenRead( archive );
				using var gzip = new GZipStream( file, CompressionMode.Decompress );
				TarFile.ExtractToDirectory( gzip, extracted, overwriteFiles: true );
			}
		}
		catch ( Exception ex )
		{
			Log.Error( $"Extracting {asset} failed: {ex.Message}" );
			Directory.Delete( tempRoot, recursive: true );
			return null;
		}

		return fetched;
	}

	/// <summary>Installs an extracted dependency and returns every file it placed.</summary>
	private static List<string> Install( RemoteDeps.Dep dep, string platform, string targetDir, string extracted )
	{
		var written = new List<string>();

		if ( dep.ExactTree is not null )
		{
			var tree = Path.Combine( extracted, dep.ExactTree );
			if ( !Directory.Exists( tree ) )
				throw new InvalidDataException( $"{dep.Tag} ({platform}) has no {dep.ExactTree}/ at its top level." );

			// All of it, root files and file modes included, and nothing of the release before. What the Linux launchers need
			// from it besides the release goes in with it, so a restore alone leaves a runtime they start on.
			Action<string, List<string>> complete = dep == RemoteDeps.DotnetRuntime && OperatingSystem.IsLinux() ? AddLinuxIcu : null;
			written.AddRange( TreeInstall.Install( tree, targetDir, complete,
				error => new IOException( $"{dep.Tag} can't replace {targetDir}, which is in use: close the editor, the game and anything else " +
					$"running from game/, then build again. The release there before is unchanged. ({error.Message})", error ),
				Log.Warning ) );
			return written;
		}

		// Clear the previous release first, or files it had and this one does not will
		// survive.
		foreach ( var stale in new[]
		{
			Path.Combine( targetDir, "lib", platform ),
			Path.Combine( targetDir, "bin", platform ),
		} )
		{
			if ( Directory.Exists( stale ) )
				Directory.Delete( stale, recursive: true );
		}

		// lib and bin nest per platform to match the .build.cs paths. Everything else,
		// include and plugins, is platform neutral.
		foreach ( var directory in Directory.EnumerateDirectories( extracted ) )
		{
			var name = Path.GetFileName( directory );

			// A release that builds more than we ship names the shipped set itself, already
			// laid out the way it lands beside the engine, so take it as it comes.
			if ( name.Equals( dep.RuntimeTree, StringComparison.OrdinalIgnoreCase ) )
			{
				foreach ( var runtimeDir in dep.RuntimeDir )
					TreeInstall.CopyDirectory( directory, Path.Combine( Absolute( runtimeDir ), platform ), written );

				continue;
			}

			var isPlatformSpecific = name.Equals( "lib", StringComparison.OrdinalIgnoreCase )
				|| name.Equals( "bin", StringComparison.OrdinalIgnoreCase );

			var destination = isPlatformSpecific
				? Path.Combine( targetDir, name, platform )
				: Path.Combine( targetDir, name );

			// Split by file, not directory: oidn ships its runtime binary and its import
			// library in the same lib/. A dependency with its own runtime tree has already
			// said what ships, so nothing here is diverted.
			if ( isPlatformSpecific && dep.RuntimeTree is null )
			{
				var runtimeDirs = dep.RuntimeDir
					.Select( d => Path.Combine( Absolute( d ), platform ) )
					.ToArray();

				TreeInstall.CopyDirectory( directory, destination, written,
					f => IsRuntimeBinary( f, dep.RuntimeExecutables ), runtimeDirs );
				continue;
			}

			TreeInstall.CopyDirectory( directory, destination, written );
		}

		return written;
	}

	/// <summary>
	/// Adds app-local ICU, which SboxBuild carries (SboxBuild.csproj), to every shared framework of the Linux .NET runtime in
	/// <paramref name="dotnetRoot"/>, and the files it placed to <paramref name="written"/>. The runtime release has no ICU and
	/// the Steam runtime needn't either; CoreLib finds it among its native search directories, the shared framework's included.
	/// Every framework version gets it, since a runtime copied over by hand can leave more than one. A library already there at
	/// its length is left alone; one missing or of another length is copied in under a temporary name and renamed over it, so a
	/// process that has the old one mapped keeps it and an interrupted copy leaves no short library behind.
	/// </summary>
	internal static void AddLinuxIcu( string dotnetRoot, List<string> written )
	{
		var framework = Path.Combine( dotnetRoot, "shared", "Microsoft.NETCore.App" );
		var versions = Directory.Exists( framework ) ? Directory.GetDirectories( framework ) : [];
		if ( versions.Length == 0 )
			throw new InvalidDataException( $"No Microsoft.NETCore.App under {framework}: restore the runtime with download-thirdparty." );

		foreach ( var version in versions ) CopyLinuxIcu( version, written );
	}

	/// <summary>Stages the same ICU for CoreCLR and the NativeAOT launcher.</summary>
	internal static void CopyLinuxIcu( string destination, List<string> written )
	{
		Directory.CreateDirectory( destination );
		var icuSource = Path.Combine( AppContext.BaseDirectory, "icu", "linux-x64" );
		foreach ( var library in new[] { "libicudata", "libicuuc", "libicui18n" } )
		{
			if ( !Directory.Exists( icuSource ) || Directory.GetFiles( icuSource, $"{library}.so.*" ).Length == 0 )
				throw new InvalidDataException( $"Missing bundled ICU library {library} in {icuSource}. Restore and rebuild SboxBuild." );
		}

		foreach ( var file in Directory.GetFiles( icuSource ) )
		{
			var target = Path.Combine( destination, Path.GetFileName( file ) );
			written.Add( target );

			var existing = new FileInfo( target );
			if ( existing.Exists && existing.Length == new FileInfo( file ).Length )
				continue;

			var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
			File.Copy( file, temporary );
			File.Move( temporary, target, overwrite: true );
		}
	}

	private static string ResolveAssetUrl( HttpClient httpClient, string tag, string asset )
	{
		var releaseUrl = $"https://api.github.com/repos/{Repo}/releases/tags/{tag}";
		Log.Detail( $"Looking up release: {releaseUrl}" );

		using var request = new HttpRequestMessage( HttpMethod.Get, releaseUrl );
		request.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );

		using var response = httpClient.Send( request );

		// A private repo answers 404 rather than 403 when the token is not accepted, so this
		// is not proof the release is missing.
		if ( response.StatusCode == HttpStatusCode.NotFound )
		{
			Log.Error( $"Could not read release {tag} from {Repo}. Either its workflow has not " +
				"published it, or GH_TOKEN/GITHUB_TOKEN is unset or not being accepted." );
			return null;
		}

		if ( !response.IsSuccessStatusCode )
		{
			Log.Error( $"Looking up release {tag} failed (HTTP {(int)response.StatusCode}). A private repo needs GH_TOKEN or GITHUB_TOKEN set." );
			return null;
		}

		using var json = JsonDocument.Parse( response.Content.ReadAsStream() );

		foreach ( var candidate in json.RootElement.GetProperty( "assets" ).EnumerateArray() )
		{
			if ( candidate.GetProperty( "name" ).GetString() == asset )
				return $"https://api.github.com/repos/{Repo}/releases/assets/{candidate.GetProperty( "id" ).GetInt64()}";
		}

		Log.Error( $"Release {tag} has no asset named {asset}." );
		return null;
	}

	/// <summary>
	/// Several of these run at once, so they report through the log rather than the status line, which
	/// the caller keeps for overall progress.
	/// </summary>
	private static bool Download( HttpClient httpClient, string url, string destination )
	{
		var archiveName = Path.GetFileName( destination );
		Log.Detail( $"Downloading {archiveName} from {url}" );
		for ( var attempt = 1; attempt <= MaxDownloadAttempts; attempt++ )
		{
			try
			{
				using var request = new HttpRequestMessage( HttpMethod.Get, url );
				request.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/octet-stream" ) );

				using var response = httpClient.Send( request, HttpCompletionOption.ResponseHeadersRead );

				// Not an error worth retrying: the caller has another source to try.
				if ( response.StatusCode == HttpStatusCode.NotFound )
					return false;

				if ( RateLimitDelay( response ) is { } delay )
				{
					Log.Warning( $"GitHub rate limited {archiveName}, waiting {delay.TotalSeconds:0}s (attempt {attempt} of {MaxDownloadAttempts})." );
					Thread.Sleep( delay );
					continue;
				}

				response.EnsureSuccessStatusCode();

				using var stream = response.Content.ReadAsStream();
				using var target = File.Create( destination );
				var length = response.Content.Headers.ContentLength;
				var clock = Stopwatch.StartNew();
				stream.CopyTo( target, 81920 );
				target.Flush();

				if ( length.HasValue && target.Length != length.Value )
					throw new IOException( $"Downloaded {archiveName} has {target.Length} bytes, expected {length.Value}." );

				Log.Detail( $"Downloaded {archiveName}: {Utility.FormatSize( target.Length )} in {clock.Elapsed.TotalSeconds:0.0}s" );
				return true;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Download attempt {attempt} for {archiveName} failed: {ex.Message}" );

				// Backing off in seconds rather than milliseconds, with jitter, so a whole build
				// matrix retrying at once does not line up on the same instant.
				var delay = TimeSpan.FromSeconds( attempt * attempt ) + TimeSpan.FromMilliseconds( Random.Shared.Next( 500 ) );
				Thread.Sleep( delay );
			}
		}

		return false;
	}

	/// <summary>
	/// How long to wait when GitHub refuses a request for rate reasons, or null when the
	/// response is not a rate limit. Unauthenticated callers get 60 requests an hour per
	/// address, which a build matrix on one runner burns through quickly, so say so.
	/// </summary>
	private static TimeSpan? RateLimitDelay( HttpResponseMessage response )
	{
		if ( response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) )
			return null;

		// Secondary limits answer with Retry-After; the primary limit reports a reset instead.
		if ( response.Headers.RetryAfter?.Delta is { } delta )
			return Clamp( delta );

		if ( response.Headers.TryGetValues( "x-ratelimit-remaining", out var remaining )
			&& remaining.FirstOrDefault() == "0" )
		{
			var reset = TimeSpan.FromMinutes( 1 );

			if ( response.Headers.TryGetValues( "x-ratelimit-reset", out var resetAt )
				&& long.TryParse( resetAt.FirstOrDefault(), out var epoch ) )
			{
				reset = DateTimeOffset.FromUnixTimeSeconds( epoch ) - DateTimeOffset.UtcNow;

				if ( reset > TimeSpan.FromMinutes( 2 ) )
				{
					Log.Error( $"GitHub's rate limit is exhausted until {DateTimeOffset.FromUnixTimeSeconds( epoch ).ToLocalTime():HH:mm}. " +
						"Set GH_TOKEN or GITHUB_TOKEN to raise it from 60 requests an hour to 5000." );
				}
			}

			return Clamp( reset );
		}

		// A plain 403 is a permission problem, not something waiting will fix.
		return null;

		static TimeSpan Clamp( TimeSpan wait ) =>
			wait < TimeSpan.FromSeconds( 1 ) ? TimeSpan.FromSeconds( 1 )
			: wait > TimeSpan.FromSeconds( 30 ) ? TimeSpan.FromSeconds( 30 )
			: wait;
	}

	/// <summary>
	/// True for files a shipped build loads at run time. Executables count only when asked
	/// for, since most of these ship a build time host tool such as dxc.exe or moc.exe.
	/// </summary>
	private static bool IsRuntimeBinary( string file, bool executables )
	{
		var name = Path.GetFileName( file );

		if ( name.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase )
			|| name.EndsWith( ".dylib", StringComparison.OrdinalIgnoreCase ) )
			return true;

		if ( executables && name.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) )
			return true;

		// Shared objects carry their version after the suffix, as in libfoo.so.1.4.3.
		return name.Contains( ".so", StringComparison.OrdinalIgnoreCase );
	}

	private static HttpClient CreateHttpClient()
	{
#pragma warning disable CA2000 // HttpClient disposes the handler.
		var handler = new HttpClientHandler
		{
			AutomaticDecompression = DecompressionMethods.Deflate | DecompressionMethods.GZip
		};
#pragma warning restore CA2000

		var client = new HttpClient( handler )
		{
			Timeout = TimeSpan.FromMinutes( 5 )
		};

		// The GitHub API rejects requests without a User-Agent.
		client.DefaultRequestHeaders.UserAgent.Add( new ProductInfoHeaderValue( "sboxbuild", "1.0" ) );

		// Optional. The CDN download needs no token, so this only matters for the API
		// fallback, where anonymous callers get 60 requests an hour per address.
		var token = Environment.GetEnvironmentVariable( "GH_TOKEN" )
			?? Environment.GetEnvironmentVariable( "GITHUB_TOKEN" );

		if ( !string.IsNullOrWhiteSpace( token ) )
			client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue( "Bearer", token );

		return client;
	}
}
