using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Borealis.Source2.Shaders;
using System.IO;
using System.Net.Http;
using GpuDevice = Borealis.Vulkan.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-corpus folder [-package-corpus-list file] [-package-corpus-cache folder] -golden-truth folder [-golden-truth-update]</c>:
/// the pinned corpus of published package shaders (<c>engine/Tests/ShaderCorpus/packages.tsv</c>: each file by its content
/// address on the CDN, its size and SHA-256) drawn as the game draws them, each picture checked against its approved image
/// (<see cref="GoldenTruthRun"/>): a cut-out material on meshes, an outline whose geometry stage is dropped, a post-processing
/// effect over the frame, a compute shader's output texture (all four channels, signed), and a decal with no embedded source (its stand-in draws
/// nothing). It checks what they draw, not only that they compile. The files are committed beside the list
/// (<c>packages/&lt;hash&gt;/</c>), so the check needs no network; one missing there is taken from the cache (default
/// <c>SBOX_PACKAGE_CORPUS_CACHE</c>, else <c>.source2/packagecorpus</c>) or downloaded (two minutes at most in all). A list
/// that lacks a required kind or has a line that isn't an entry fails, as does a file it can't have. Writes each picture and
/// <c>results.txt</c> into the folder; returns the number of failures.
/// </summary>
internal static class PackageCorpus
{
	public static bool Requested => Args.String( "-package-corpus" ) is not null;

	/// <summary>A pinned file: its id, what it checks, its path in its package, where it's published, its size and SHA-256.</summary>
	internal sealed record Entry( string Id, string Kind, string Path, string Url, long Bytes, string Sha256 );

	/// <summary>The kinds of shader the corpus has to check, each at least once.</summary>
	internal static readonly string[] RequiredKinds = ["cutout", "outline", "post", "compute", "decal"];

	/// <summary>
	/// The pinned files of a list: one a line, tab-separated, <c>#</c> for comments. A line that isn't a whole entry, or a list
	/// without every one of <see cref="RequiredKinds"/>, is an error rather than an entry left out.
	/// </summary>
	internal static List<Entry> Read( string file )
	{
		var entries = new List<Entry>();
		foreach ( var line in File.ReadAllLines( file ).Where( l => l.Trim().Length > 0 && !l.StartsWith( '#' ) ) )
		{
			var p = line.Split( '\t' );
			if ( p.Length < 6 || !long.TryParse( p[4].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var bytes ) || p[5].Trim().Length != 64 )
				throw new InvalidDataException( $"{Path.GetFileName( file )}: not an entry (id, kind, path, url, bytes, sha256): {line}" );
			entries.Add( new Entry( p[0].Trim(), p[1].Trim(), p[2].Trim(), p[3].Trim(), bytes, p[5].Trim().ToLowerInvariant() ) );
		}

		if ( RequiredKinds.FirstOrDefault( k => !entries.Any( e => e.Kind == k ) ) is { } missing )
			throw new InvalidDataException( $"{Path.GetFileName( file )}: no {missing} entry; the corpus checks one of each of {string.Join( ", ", RequiredKinds )}" );
		return entries;
	}

	/// <summary>
	/// A pinned file from the fixtures committed beside the list (<c>packages/&lt;hash&gt;/&lt;file&gt;</c>), so the check needs
	/// no network; null when it isn't there or isn't the pinned file.
	/// </summary>
	internal static string Fixture( Entry entry, string fixtures )
	{
		var path = System.IO.Path.Combine( fixtures, entry.Sha256[..16], System.IO.Path.GetFileName( entry.Path ) );
		return File.Exists( path ) && Matches( File.ReadAllBytes( path ), entry ) ? path : null;
	}

	/// <summary>
	/// The pinned file in <paramref name="cache"/>, downloaded with <paramref name="download"/> (the CDN by default) when it isn't
	/// there; null, with why in <paramref name="why"/>, when it can't be had or isn't the pinned file. Only a file of the
	/// pinned size and hash is kept or used.
	/// </summary>
	internal static string Fetch( Entry entry, string cache, out string why, Func<string, byte[]> download = null )
	{
		why = null;
		var path = System.IO.Path.Combine( cache, entry.Sha256[..16], System.IO.Path.GetFileName( entry.Path ) );
		if ( File.Exists( path ) && Matches( File.ReadAllBytes( path ), entry ) ) return path;

		download ??= Download;
		for ( int attempt = 1; attempt <= 2 && DateTime.UtcNow < downloadDeadline; attempt++ )
		{
			try
			{
				var bytes = download( entry.Url );
				if ( !Matches( bytes, entry ) )
				{
					why = $"the published file isn't the pinned one ({bytes.Length} bytes)";
					return null;
				}

				Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );
				var temporary = $"{path}.{Environment.ProcessId}.tmp";
				File.WriteAllBytes( temporary, bytes );
				File.Move( temporary, path, overwrite: true );
				return path;
			}
			catch ( Exception e ) when ( e is HttpRequestException or System.Threading.Tasks.TaskCanceledException or IOException or UnauthorizedAccessException )
			{
				why = $"couldn't download it ({e.Message})";
			}
		}

		return null;
	}

	static bool Matches( byte[] bytes, Entry entry ) =>
		bytes.Length == entry.Bytes && Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( bytes ) ).Equals( entry.Sha256, StringComparison.OrdinalIgnoreCase );

	static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds( 30 ) };

	// Downloads stop being tried after this: a run never waits on the network for more than two minutes in all
	static DateTime downloadDeadline = DateTime.UtcNow.AddMinutes( 2 );

	static byte[] Download( string url ) => Http.GetByteArrayAsync( url ).GetAwaiter().GetResult();

	public static int Run()
	{
		// The golden truth check reads the log's queued messages, which only the main thread may
		ThreadSafe.MarkMainThread();
		var folder = Path.GetFullPath( Args.String( "-package-corpus" ) );
		Directory.CreateDirectory( folder );
		var game = ContentFiles.FindGame();
		var core = game.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var gameFolder = Path.GetDirectoryName( core );
		var list = Args.String( "-package-corpus-list" ) ?? Path.Combine( gameFolder, "..", "engine", "Tests", "ShaderCorpus", "packages.tsv" );
		var cache = Args.String( "-package-corpus-cache" ) ?? Environment.GetEnvironmentVariable( "SBOX_PACKAGE_CORPUS_CACHE" ) ?? Path.Combine( gameFolder, ".source2", "packagecorpus" );
		var fixtures = Path.Combine( Path.GetDirectoryName( Path.GetFullPath( list ) ), "packages" );
		List<Entry> entries;
		try
		{
			entries = Read( list );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or UnauthorizedAccessException )
		{
			Console.WriteLine( $"Package corpus: {e.Message}" );
			return 1;
		}

		downloadDeadline = DateTime.UtcNow.AddMinutes( 2 );

		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab package corpus",
			Validation = Args.Has( "-validation" ) || Args.Has( "-vulkan_enable_validation" ),
			Presentation = false,
			Message = m =>
			{
				if ( m.Severity != MessageSeverity.Error && !m.Text.Contains( "Validation", StringComparison.OrdinalIgnoreCase ) ) return;
				Console.WriteLine( $"Borealis.Vulkan: {m.Severity} {m.Text}" );
				if ( GoldenTruthRun.Enabled ) GoldenTruthRun.Validation( m.Text );
			},
		} );
		GoldenTruthRun.Adapter = gpu.Adapter.Name;
		if ( gpu.ValidationEnabled ) GoldenTruthRun.ValidationLayer();

		var results = new List<string>();
		var failed = 0;
		var previous = RenderHost.Current;
		try
		{
			foreach ( var entry in entries )
			{
				string result;
				// The committed fixture first (no network), else the cache or the CDN; a file it can't have fails the check,
				// since the fixtures are in the checkout
				string why = null;
				if ( (Fixture( entry, fixtures ) ?? Fetch( entry, cache, out why )) is not { } file )
				{
					result = $"unavailable: {why}";
					Console.WriteLine( $"package corpus: {entry.Id}: {result}" );
					results.Add( $"{entry.Id}\t{entry.Kind}\t{result}" );
					failed++;
					continue;
				}

				try
				{
					var (pixels, width, height) = Draw( gpu, entry, file, Path.Combine( folder, "content", entry.Id ) );
					var picture = Path.Combine( folder, $"{entry.Id}.png" );
					var rgba = new byte[pixels.Length * 4];
					for ( int i = 0; i < pixels.Length; i++ ) (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (pixels[i].r, pixels[i].g, pixels[i].b, (byte)255);
					File.WriteAllBytes( picture, BorealisVulkanSample.Capture.Png( rgba, width, height ) );

					if ( GoldenTruthRun.Enabled )
					{
						var golden = GoldenTruthRun.Check( entry.Id, picture, $"{entry.Id}.png" );
						result = golden.Passed ? $"matches ({golden.Text})" : $"differs: {golden.Text}";
						if ( !golden.Passed ) failed++;
					}
					else result = "drawn";
				}
				catch ( Exception e ) when ( e is InvalidOperationException or IOException or InvalidDataException or ArgumentException or NullReferenceException )
				{
					result = $"failed: {e.GetType().Name}: {e.Message}";
					failed++;
				}

				Console.WriteLine( $"package corpus: {entry.Id} ({entry.Kind}): {result}" );
				results.Add( $"{entry.Id}\t{entry.Kind}\t{result}" );
			}
		}
		finally
		{
			gpu.WaitIdle();
			RenderHost.Current = previous;
		}

		if ( GoldenTruthRun.Enabled && !GoldenTruthRun.Finish() )
		{
			results.Add( "(teardown)\t\tvalidation messages after the last check" );
			failed++;
		}

		File.WriteAllLines( Path.Combine( folder, "results.txt" ), results );
		Console.WriteLine( $"Package corpus: {entries.Count} pinned, {results.Count( r => r.Contains( "\tmatches", StringComparison.Ordinal ) )} match, {results.Count( r => r.Contains( "\tunavailable", StringComparison.Ordinal ) )} unavailable, {failed} failed" );
		return failed;
	}

	/// <summary>
	/// What a pinned file draws, as the game draws it: the file under its package path in a content root of its own, a
	/// material on it with the rope's texture in every texture. A compute shader writes its output texture (<c>Result</c>),
	/// a post-processing effect draws over a frame of the scene, anything else draws the lab's scene (a sphere, a box and the
	/// ground), alpha-tested for a cut-out.
	/// </summary>
	static (Color32[] Pixels, int Width, int Height) Draw( GpuDevice gpu, Entry entry, string file, string stage )
	{
		var relative = entry.Path.Replace( '\\', '/' );
		Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( stage, relative ) ) );
		File.Copy( file, Path.Combine( stage, relative ), true );

#pragma warning disable CA2000 // Disposed at the end (the analyzer loses it through the render host)
		using var device = new BackendDevice( gpu );
#pragma warning restore CA2000
		device.Content.Add( stage );
		device.Passes.CompileInBackground = false;
		device.Passes.UseOffline = false;
		device.Passes.CacheFolder = Path.Combine( stage, ".passes" );
		device.Passes.EmbeddedFolder = Path.Combine( stage, ".embedded" );
		string error = null;
		device.Passes.Error = m => error ??= m;
		device.Shaders.Unloaded = m => error ??= m;
		RenderHost.Current = new BackendRenderHost( device );

		if ( ((Borealis.GpuDevice)device).CreateMaterial( entry.Id, Path.ChangeExtension( relative, ".shader" ) ) is not BackendMaterial { Shader: not null } material )
			throw new InvalidOperationException( $"{relative} doesn't load: {error}" );

		if ( entry.Kind == "compute" ) return Compute( device, material.Shader );

		var color = SurfaceParity.Rope( device ).Color;
		foreach ( var variable in material.Shader.Programs.Where( p => p is not null ).SelectMany( p => p.Variables ).Where( v => v.Name.StartsWith( "g_t", StringComparison.Ordinal ) ).Select( v => v.Name ).Distinct() )
			material.SetTexture( variable, (BackendTexture)device.LoadTexture( color ) );

		Color32[] pixels;
		if ( entry.Kind == "post" )
		{
			var scene = (BackendMaterial)((Borealis.GpuDevice)device).CreateMaterial( "error", ShaderLibrary.ErrorShader );
			pixels = PackageShaders.DrawScreen( device, material, SurfaceParity.Render( device, scene ), post: true, color );
		}
		else pixels = SurfaceParity.Render( device, material, alphaTest: entry.Kind == "cutout" );

		if ( error is not null ) throw new InvalidOperationException( error );
		return (pixels, SurfaceParity.Width, SurfaceParity.Height);
	}

	const int ComputeSize = 64;

	/// <summary>A float of a compute result as a byte: -1 is 0, 0 is 128, 1 is 255; past them, the ends.</summary>
	static byte Signed( float v ) => (byte)Math.Clamp( (int)MathF.Round( (v + 1) * 127.5f ), 0, 255 );

	/// <summary>
	/// A compute shader's output: its <c>Result</c> texture, filled white first, after one dispatch over it (8x8 threads a group,
	/// as the corpus's compute shaders declare).
	/// </summary>
	static (Color32[] Pixels, int Width, int Height) Compute( BackendDevice device, ShaderFile shader )
	{
		var gpu = device.Gpu;
		using var drawer = new ShaderDrawer( device );
		var usage = TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.CopyDestination | TextureUsage.CopySource;
		var result = gpu.CreateTexture( TextureInfo.Texture2D( ComputeSize, ComputeSize, Format.RGBA32Float, name: "Package corpus result" ) with { Usage = usage } );
		var readback = gpu.CreateBuffer( new BufferInfo { Size = ComputeSize * ComputeSize * 16, Memory = MemoryLocation.Readback, Name = "Package corpus readback" } );
		try
		{
			var white = new byte[ComputeSize * ComputeSize * 16];
			var one = BitConverter.GetBytes( 1.0f );
			for ( int i = 0; i < white.Length; i += 4 ) one.CopyTo( white, i );

			for ( int attempt = 0; ; attempt++ )
			{
				var list = gpu.BeginCommandList( QueueType.Graphics, "Package corpus compute" );
				var context = new GraphicsContext( gpu, drawer, list );
				list.Barrier( TextureBarrier.Transition( result, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
				list.UpdateTexture( result, white, 0, 0, ComputeSize, ComputeSize );
				context.Track( result, ImageLayout.CopyDestination );
				var attributes = new ShaderAttributes();
				attributes.Set( "Result", result );
				var dispatched = context.Dispatch( shader, attributes, ComputeSize / 8, ComputeSize / 8, 1 );
				list.Barrier( TextureBarrier.Transition( result, context.LayoutOf( result ), ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
				list.CopyTextureToBuffer( result, 0, 0, readback );
				list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
				gpu.Wait( gpu.Submit( list ) );
				context.Release();
				if ( dispatched ) break;
				if ( attempt >= 4 ) throw new InvalidOperationException( "the dispatch didn't run (its pipeline never came)" );
				SurfaceParity.WaitForPipelines( device );
			}

			var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( gpu.Map( readback ) );
			// All four channels, signed (-1..1 over the bytes): red, green and blue on the left, alpha as grey on the right, so a
			// result that leaves alpha or writes a negative value doesn't look like the right one
			var pixels = new Color32[ComputeSize * 2 * ComputeSize];
			for ( int y = 0; y < ComputeSize; y++ )
			{
				for ( int x = 0; x < ComputeSize; x++ )
				{
					var i = (y * ComputeSize + x) * 4;
					pixels[y * ComputeSize * 2 + x] = new Color32( Signed( floats[i] ), Signed( floats[i + 1] ), Signed( floats[i + 2] ), 255 );
					var a = Signed( floats[i + 3] );
					pixels[y * ComputeSize * 2 + ComputeSize + x] = new Color32( a, a, a, 255 );
				}
			}

			return (pixels, ComputeSize * 2, ComputeSize);
		}
		finally
		{
			gpu.Destroy( readback );
			gpu.Destroy( result );
		}
	}
}
