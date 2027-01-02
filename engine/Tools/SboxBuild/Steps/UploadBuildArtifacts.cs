using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.FileSystemGlobbing;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Packages a complete, ready-to-run build of the game into a single zip and
/// uploads it to R2 so it can be downloaded and launched. Alongside it goes a much
/// smaller zip with just what PackageBuild and ShaderCompiler need to run.
/// </summary>
internal class UploadBuildArtifacts
{
	// What to package, mirrors the Steam depot mappings mostly
	// This doesn't have to be perfect
	private static readonly string[] IncludeGlobs =
	{
		"*.exe",
		"sbox",
		"sbox-dev",
		"sbox-launcher",
		"sbox-server",
		"benchmark",
		".version",
		"thirdpartylegalnotices.txt",
		"thirdpartylegalnotices/**",
		"bin/win64/**",
		"bin/linuxsteamrt64/**",
		"bin/osxarm64/**",
		"bin/managed/**",
		// Windows's .NET runtime. Linux's is in bin/dotnet-linuxsteamrt64 on the ship runner and isn't packaged: the zip is run
		// and published on Windows (steam_branch.yml pushes the win64 and content depots from it, the public sync takes bin/<platform>
		// and the assets), and the Linux launchers in it, which look for .NET in bin/dotnet alone, don't start from it
		"bin/dotnet/**",
		"bin/assettypes.txt",
		"addons/**",
		"core/**",
		"config/**",
		"editor/**",
		"mounts/**",
		"samples/**",
		"templates/**"
	};

	// What to strip - debug symbols, uncompiled source assets, etc.
	// Mirrors the FileExclusion entries in steamworks/depot.game.content.vdf
	// (Steam's '*' crosses path separators, so those map to '**' globs here).
	private static readonly string[] ExcludeGlobs =
	{
		// Debug symbols (not in the depot, but pointless to ship)
		"**/*.pdb",
		"**/*.dbg",

		// Uncompiled source assets
		"**/*.psd",
		"**/*.exr",
		"**/*.tif",
		"**/*.tiff",
		"**/*.vtex",
		"**/*.fbx",
		"**/*.dmx",
		"**/*.ma",
		"**/*.max",
		"**/*.lxo",

		// Code objects / project files / intermediates
		"**/obj/**",
		"**/*.sln",
		"**/*.csproj",
		"**/*.codegen",
		"**/.intermediate/**",
		"**/.sbox/**",
		"**/.vs/**",
		"**/*.code-workspace",
		"**/unittest/**",
		"addons/*/Properties/**",

		"**/materials/**/*.txt",

		// core/ uncompiled bits not covered by the blanket globs above
		"core/**/*.meta",
		"core/debug/**/*.tga",
		"core/dev/**/*.tga",
		// Keep directly loaded gizmo and editor tool PNGs; exclude material compiler inputs.
		"core/materials/default/**/*.png",
		"core/materials/dev/**/*.png",
		"core/materials/editor/**/*.png",
		"core/materials/models/**/*.png",
		"core/materials/postprocess/**/*.png",
		"core/materials/tools/new/**/*.png",
		"core/textures/**/*.png",

		// core/sounds - allow core/sounds/editor/*.wav, strip the rest of the raws
		"core/sounds/**/*.sound",
		"core/sounds/ambience/**/*.wav",
		"core/sounds/footsteps/**/*.wav",
		"core/sounds/impacts/**/*.wav",
		"core/sounds/physics/**/*.wav",
		"core/sounds/water/**/*.wav",

		// Shader source - explicitly not allowed to ship
		"core/shaders/ambient_cube.fxc",
		"core/shaders/baked_lighting_constants.fxc",
		"core/shaders/bump_strength.fxc",
		"core/shaders/encoded_normals.fxc",
		"core/shaders/ffd.fxc",
		"core/shaders/instancing.fxc",
		"core/shaders/irradiance_probe_lighting.fxc",
		"core/shaders/irradiance_volume.fxc",
		"core/shaders/light_probe_volume.fxc",
		"core/shaders/math_general.fxc",
		"core/shaders/mathlib_base.fxc",
		"core/shaders/morph.fxc",
		"core/shaders/octohedral_encoding.fxc",
		"core/shaders/parallax_occlusion.fxc",
		"core/shaders/pcss.fxc",
		"core/shaders/post_process_common.fxc",
		"core/shaders/quad_overdraw_ps.fxc",
		"core/shaders/sheet_sampling.fxc",
		"core/shaders/sky.fxc",
		"core/shaders/ssbump.fxc",
		"core/shaders/transform_buffer.fxc",
		"core/shaders/volumetric_fog.fxc",
		"core/shaders/vs_decompress.fxc",

		// The legacy include set old .shader code compiles against: engine2 embeds it (ShaderProc), so the files don't ship
		"core/shaders/legacy/**",

		// The private VFX sources gone from core; the names the engine's Slang shaders took since (skin.shader, ...) ship
		"core/shaders/complex.shader",
		"core/shaders/generic.shader",
		"core/shaders/simple.shader",

		// addons raw assets
		"addons/**/*.tga",
		"addons/benchmark/**/*.meta",
		"addons/benchmark/**/*.obj",
		"addons/content/**/*.png",
		"addons/content/**/*.meta",
		"addons/citizen/Assets/models/**/*_color.png",
		"addons/citizen/Assets/models/**/*_normal.png",
		"addons/citizen/Assets/models/**/*_bentnormal.png",
		"addons/citizen/Assets/models/**/*_depth.png",
		"addons/citizen/Assets/models/**/*_translucency.png",
		"addons/citizen/Assets/models/**/*_alpha.png",
		"addons/citizen/Assets/models/**/*_opacity.png",
		"addons/citizen/Assets/models/**/*_specular.png",
		"addons/citizen/Assets/models/**/*_direction.png",
		"addons/citizen/Assets/models/**/*_rough.png",
		"addons/citizen/Assets/models/**/*_roughness.png",
		"addons/citizen/Assets/models/**/*_ao.png",
		"addons/citizen/Assets/models/**/*_ambient.png",
		"addons/citizen/Assets/models/**/*_metal.png"
	};

	// The compilers build is the slice of the full build that PackageBuild and ShaderCompiler need,
	// so the backend's compile workers don't have to download everything. It's picked from the full
	// build's files, so anything stripped above stays stripped here.
	private static readonly string[] CompilerIncludeGlobs =
	{
		// PackageBuild compiles against bin/managed, ShaderCompiler runs from it, both on the .NET runtime beside it
		"bin/managed/**",
		"bin/dotnet/**",

		// ShaderCompiler boots the engine with the resource compiler, which needs these
		"bin/assettypes.txt",
		"bin/win64/animationsystem.dll",
		"bin/win64/box2d.dll",
		"bin/win64/box3d.dll",
		"bin/win64/dxcompiler.dll",
		"bin/win64/engine2.dll",
		"bin/win64/filesystem_stdio.dll",
		"bin/win64/materialsystem2.dll",
		"bin/win64/meshsystem.dll",
		"bin/win64/modeldoc_utils.dll",
		"bin/win64/openxr_loader.dll",
		"bin/win64/resourcecompiler.dll",
		"bin/win64/schemasystem.dll",
		"bin/win64/SDL3.dll",
		"bin/win64/sentry.dll",
		"bin/win64/slang-compiler.dll",
		"bin/win64/slang.dll",
		"bin/win64/steam_api64.dll",
		"bin/win64/tier0.dll",

		// Shader includes, plus the error assets the engine loads at startup (the error shader is its Slang module alone)
		"core/shaders/**/*.fxc",
		"core/shaders/**/*.slangh",
		"core/shaders/**/*.hlsl",
		"core/shaders/**/*.h",
		"core/shaders/**/*.cpp",
		"core/shaders/error.shader",
		"core/shaders/error.shader_c",
		"core/materials/error.vmat_c"
	};

	private static readonly string[] CompilerExcludeGlobs =
	{
		"bin/managed/**/*.xml"
	};

	// What the compilers build has that the full build doesn't ship: ShaderCompiler runs without native, so it reads the
	// legacy include set, which the game reads from engine2, as files
	private static readonly string[] CompilerUnshippedGlobs =
	{
		"core/shaders/legacy/**"
	};

	// The engine mounts these at startup and throws if they're missing, but nothing in them is needed
	private static readonly string[] CompilerEmptyFolders =
	{
		"game/addons/citizen/Assets/",
		"game/addons/content/Assets/",
	};

	internal ExitCode Run( bool useManifest = false, Func<ExitCode> validate = null, string requiredJob = null )
	{
		Task<ExitCode> checks = null;
		string temp = null;
		try
		{
			// Snapshot both file lists before tests can create files under game/.
			var root = Directory.GetCurrentDirectory();
			var content = useManifest ? ContentManifest.Read( Path.Combine( root, "game" ) ) : null;
			var files = CollectRunnableFiles( root, content );
			var compilerFiles = SelectCompilerFiles( root, files );
			if ( validate is not null )
				checks = Task.Run( validate );

			if ( files.Count == 0 )
				throw new InvalidOperationException( "No runnable files found. Did the build and content steps run?" );

			var commit = GetCommit();
			if ( string.IsNullOrEmpty( commit ) )
				throw new InvalidOperationException( "Unable to determine the build commit." );

			var connection = R2.CreateS3Client();
			if ( connection is null ) return ExitCode.Failure;
			using var s3 = connection.Value.Client;
			var bucket = connection.Value.Bucket;

			temp = Directory.CreateTempSubdirectory( "sbox-build-" ).FullName;
			var zip = Path.Combine( temp, "build.zip" );
			var compilers = Path.Combine( temp, "compilers.zip" );
			var key = $"builds/{commit}.zip";
			var compilerKey = $"builds/{commit}-compilers.zip";

			// Upload completed ranges while compressing. R2 keeps the parts private
			// until the writer closes successfully. Leave CPU time for test hosts.
			int? workers = checks is null ? null : Math.Clamp( Environment.ProcessorCount / 2, 1, 12 );
			var parts = Channel.CreateUnbounded<(int Number, int Length)>();
			using var stop = new CancellationTokenSource();
			var upload = UploadParts( s3, bucket, zip, key, parts.Reader, stop.Token );
			var publish = false;
			bool uploaded;
			try
			{
				Log.Info( $"Packaging {files.Count} files and uploading {key}..." );
				ParallelZip.CreateInParts( zip, files, content, UploadPartSize,
					( number, length ) => parts.Writer.TryWrite( (number, length) ), workers );
				ParallelZip.Create( compilers, compilerFiles, CompilerEmptyFolders, content, maxWorkers: workers );

				if ( checks is not null && checks.GetAwaiter().GetResult() != ExitCode.Success )
				{
					Log.Warning( "Build validation failed. Discarding both archives." );
					return ExitCode.Failure;
				}

				if ( requiredJob is not null && !GitHubActions.WaitForJobSuccess( requiredJob ).GetAwaiter().GetResult() )
					return ExitCode.Failure;

				// Publish the main archive last so a compiler upload failure can't expose a runnable build.
				publish = UploadZip( s3, bucket, compilers, compilerKey );
				if ( !publish ) return ExitCode.Failure;
			}
			finally
			{
				if ( !publish ) stop.Cancel();
				parts.Writer.TryComplete();
				uploaded = upload.GetAwaiter().GetResult();
			}

			if ( !uploaded )
			{
				GitHubActions.Note( "multipart upload failed, retrying from disk" );
				if ( !UploadZip( s3, bucket, zip, key ) ) return ExitCode.Failure;
			}

			var size = new FileInfo( zip ).Length;
			Utility.SetGitHubEnv( "BUILD_ARTIFACT_BYTES", size.ToString() );
			Link( "Build", key );
			Link( "Compilers", compilerKey );
			GitHubActions.Note( $"{Utility.FormatSize( size )}, compilers {Utility.FormatSize( new FileInfo( compilers ).Length )}" );
			return ExitCode.Success;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Build artifact upload failed with error: {ex}" );
			return ExitCode.Failure;
		}
		finally
		{
			if ( temp is not null )
			{
				try { Directory.Delete( temp, true ); }
				catch ( Exception ex ) { Log.Warning( $"Could not clean up {temp}: {ex.Message}" ); }
			}

			// A packaging failure must not hide test results.
			if ( checks is null ) validate?.Invoke();
			else if ( !checks.IsCompleted ) checks.GetAwaiter().GetResult();
		}
	}

	private static void Link( string label, string key )
	{
		var url = $"{R2.PublicBaseUrl}/{key}";
		Log.Info( $"{label} artifact available at {url}" );
		GitHubActions.AddLink( label, url );
	}

	/// <summary>
	/// Gathers the files that make up a runnable build by applying the depot-style
	/// include/exclude globs (see <see cref="IncludeGlobs"/> / <see cref="ExcludeGlobs"/>)
	/// to the <c>game/</c> folder.
	/// </summary>
	internal static List<(string EntryPath, string AbsolutePath)> CollectRunnableFiles( string repoRoot, IReadOnlyDictionary<string, string> content = null )
	{
		var gameRoot = Path.Combine( repoRoot, "game" );
		if ( !Directory.Exists( gameRoot ) )
			return new List<(string, string)>();

		var matcher = new Matcher( StringComparison.OrdinalIgnoreCase );
		matcher.AddIncludePatterns( IncludeGlobs );
		matcher.AddExcludePatterns( ExcludeGlobs );

		var files = new List<(string EntryPath, string AbsolutePath)>();
		foreach ( var absolutePath in matcher.GetResultsInFullPath( gameRoot ) )
		{
			// Entry paths stay relative to the repo root so extracting yields a game/ folder.
			var entry = ToForwardSlash( Path.GetRelativePath( repoRoot, absolutePath ) );
			var extension = Path.GetExtension( absolutePath );

			// Project templates need their source files. Shipped models and materials use compiled assets.
			if ( !entry.StartsWith( "game/templates/", StringComparison.OrdinalIgnoreCase ) &&
				(extension.Equals( ".vmdl", StringComparison.OrdinalIgnoreCase ) ||
				extension.Equals( ".vmat", StringComparison.OrdinalIgnoreCase )) )
				continue;

			files.Add( (entry, absolutePath) );
		}

		// Use the manifest for generated content so removed files
		// fail the ZIP read and unrelated test outputs never enter the archive.
		if ( content is not null )
		{
			var tracked = SyncPublicRepo.GetTrackedGamePaths( repoRoot );
			files.RemoveAll( file => Sandbox.ContentBuild.ContentRoots.IsRuntimeFile( file.AbsolutePath )
				&& (!tracked.Contains( file.EntryPath ) || content.ContainsKey( file.AbsolutePath )) );
			foreach ( var match in matcher.Match( gameRoot, content.Keys ).Files )
				files.Add( ("game/" + ToForwardSlash( match.Path ), Path.GetFullPath( match.Path, gameRoot )) );
		}

		return files;
	}

	/// <summary>
	/// Picks the files PackageBuild and ShaderCompiler need out of the full build
	/// (see <see cref="CompilerIncludeGlobs"/>).
	/// </summary>
	private static List<(string EntryPath, string AbsolutePath)> SelectCompilerFiles( string repoRoot, IReadOnlyCollection<(string EntryPath, string AbsolutePath)> files )
	{
		var matcher = new Matcher( StringComparison.OrdinalIgnoreCase );
		matcher.AddIncludePatterns( CompilerIncludeGlobs );
		matcher.AddExcludePatterns( CompilerExcludeGlobs );

		var gameRoot = Path.Combine( repoRoot, "game" );
		var selected = matcher.Match( gameRoot, files.Select( x => x.AbsolutePath ) ).Files
			.Select( x => ToForwardSlash( Path.Combine( "game", x.Path ) ) )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

		var unshipped = new Matcher( StringComparison.OrdinalIgnoreCase );
		unshipped.AddIncludePatterns( CompilerUnshippedGlobs );
		var extra = unshipped.GetResultsInFullPath( gameRoot )
			.Select( x => (EntryPath: ToForwardSlash( Path.GetRelativePath( repoRoot, x ) ), AbsolutePath: x) )
			.Where( x => !selected.Contains( x.EntryPath ) );

		return files.Where( x => selected.Contains( x.EntryPath ) ).Concat( extra ).ToList();
	}

	/// <summary>
	/// One part at a time only managed ~13MB/s. R2 rate limits writes to the same object
	/// (https://developers.cloudflare.com/r2/platform/limits/), and the SDK default of 10
	/// parallel 5MiB parts got rejected with "Reduce your concurrent request rate for the
	/// same object" - but a few big parts at once is a much lower request rate than that.
	/// Retries go back to one at a time in case R2 still doesn't like it.
	/// </summary>
	private const int UploadConcurrency = 4;

	/// <summary>
	/// Big parts keep the request rate down: a ~5GB archive is ~40 requests at 128MiB
	/// rather than ~1000 at the SDK's 5MiB default.
	/// </summary>
	private const int UploadPartSize = 128 * 1024 * 1024;

	private static async Task<bool> UploadParts( IAmazonS3 s3, string bucket, string path, string key, ChannelReader<(int Number, int Length)> parts, CancellationToken stop )
	{
		string id = null;
		try
		{
			var start = await s3.InitiateMultipartUploadAsync( new InitiateMultipartUploadRequest
			{
				BucketName = bucket,
				Key = key,
				ContentType = "application/zip"
			} );
			id = start.UploadId;
			var tags = new ConcurrentBag<PartETag>();
			await Parallel.ForEachAsync( parts.ReadAllAsync( stop ), new ParallelOptions { MaxDegreeOfParallelism = UploadConcurrency, CancellationToken = stop }, async ( part, token ) =>
			{
				using var input = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, FileOptions.Asynchronous );
				var offset = (part.Number - 1L) * UploadPartSize;
				input.Position = offset;
				var digest = await PartDigest( input, part.Length, token );
				input.Position = offset;
				var result = await s3.UploadPartAsync( new UploadPartRequest
				{
					BucketName = bucket,
					Key = key,
					UploadId = id,
					PartNumber = part.Number,
					InputStream = input,
					PartSize = part.Length,
					MD5Digest = digest,
					DisablePayloadSigning = true,
					DisableDefaultChecksumValidation = true
				}, token );
				tags.Add( new PartETag( part.Number, result.ETag ) );
			} );
			stop.ThrowIfCancellationRequested();
			await s3.CompleteMultipartUploadAsync( new CompleteMultipartUploadRequest
			{
				BucketName = bucket,
				Key = key,
				UploadId = id,
				PartETags = tags.OrderBy( t => t.PartNumber ).ToList()
			} );
			Log.Info( $"Uploaded {key} in {tags.Count} parts" );
			return true;
		}
		catch ( Exception ex )
		{
			if ( !stop.IsCancellationRequested )
				Log.Warning( $"Multipart upload of {key} failed: {ex.Message}" );
			if ( id is not null )
			{
				try { await s3.AbortMultipartUploadAsync( new AbortMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = id } ); }
				catch ( Exception abort ) { Log.Warning( $"Could not abort upload: {abort.Message}" ); }
			}
			return false;
		}
	}

	// Content-MD5 covers this part only. Avoid holding four full 128 MiB parts alongside
	// the compressor's buffers, and never read into the next part of the growing file.
	private static async Task<string> PartDigest( Stream input, int remaining, CancellationToken token )
	{
		using var hash = IncrementalHash.CreateHash( HashAlgorithmName.MD5 );
		var buffer = ArrayPool<byte>.Shared.Rent( 1024 * 1024 );
		try
		{
			while ( remaining > 0 )
			{
				var size = Math.Min( remaining, buffer.Length );
				await input.ReadExactlyAsync( buffer.AsMemory( 0, size ), token );
				hash.AppendData( buffer, 0, size );
				remaining -= size;
			}
			return Convert.ToBase64String( hash.GetHashAndReset() );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	private static bool UploadZip( IAmazonS3 s3, string bucket, string zipPath, string key )
	{
		const int attempts = 3;

		for ( var attempt = 1; attempt <= attempts; attempt++ )
		{
			var concurrency = attempt == 1 ? UploadConcurrency : 1;
			Log.Info( $"Uploading build artifact to {key} ({concurrency} part(s) at a time)..." );

			try
			{
				var timer = System.Diagnostics.Stopwatch.StartNew();

				// TransferUtility handles multipart upload + retries for large archives.
				using var transfer = new TransferUtility( s3, new TransferUtilityConfig
				{
					ConcurrentServiceRequests = concurrency
				} );

				var request = new TransferUtilityUploadRequest
				{
					BucketName = bucket,
					Key = key,
					FilePath = zipPath,
					ContentType = "application/zip",
					PartSize = UploadPartSize,
					// R2 doesn't implement Streaming SigV4 (the SDK's default for upload bodies):
					// "STREAMING-AWS4-HMAC-SHA256-PAYLOAD not implemented". Disable payload signing
					// (and the default checksum) - TransferUtility propagates both to each part upload.
					DisablePayloadSigning = true,
					DisableDefaultChecksumValidation = true
				};

				transfer.UploadAsync( request ).GetAwaiter().GetResult();

				var megabytes = new FileInfo( zipPath ).Length / 1024.0 / 1024.0;
				Log.Info( $"Uploaded {key} in {timer.Elapsed.TotalSeconds:0}s ({megabytes / timer.Elapsed.TotalSeconds:0} MB/s)" );
				return true;
			}
			catch ( Exception ex )
			{
				var detail = ex is AmazonS3Exception s3Ex
					? $"{s3Ex.Message} (code {s3Ex.ErrorCode}, http {(int)s3Ex.StatusCode})"
					: ex.Message;

				if ( attempt == attempts )
				{
					Log.Error( $"Failed to upload build artifact to {key}: {detail}" );
					return false;
				}

				// Throttling and transient R2 errors are worth another go - the archive is
				// already on disk, so the only cost is the re-upload.
				var backoff = TimeSpan.FromSeconds( 15 * attempt );
				Log.Warning( $"Upload attempt {attempt}/{attempts} failed: {detail} - retrying in {backoff.TotalSeconds:0}s" );
				Thread.Sleep( backoff );
			}
		}

		return false;
	}

	/// <summary>
	/// The immutable commit this build is keyed by. Prefers the CI-provided
	/// commit, falling back to the local git HEAD.
	/// </summary>
	private static string GetCommit()
	{
		var sha = Utility.BuildCommit();
		if ( sha is not null )
			return sha;

		string head = null;
		Utility.RunProcess( "git", "rev-parse HEAD", onDataReceived: ( _, e ) =>
		{
			if ( !string.IsNullOrWhiteSpace( e.Data ) )
				head ??= e.Data.Trim();
		} );

		return head;
	}

	private static string ToForwardSlash( string path ) => path.Replace( '\\', '/' );
}
