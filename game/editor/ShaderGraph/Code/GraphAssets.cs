using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>Graph files are replaced only after a successful edit. A revision identifies the exact text read.</summary>
internal static partial class GraphAssets
{
	internal static string ImageKind( Texture texture ) => texture.IsVolume ? "Texture3D" : texture.IsCube ? "TextureCube" : texture.IsArray ? "Texture2DArray" : "TextureSampler";
	private static readonly object writeLock = new();
	private static bool IsProjectAsset( string path )
	{
		var relative = Path.GetRelativePath( Project.Current.GetAssetsPath(), path );
		return !Path.IsPathRooted( relative ) && relative != ".." && !relative.StartsWith( ".." + Path.DirectorySeparatorChar );
	}

	internal static bool IsFunctionFile( string path ) => path?.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) == true;

	internal static bool IsGraphFile( string path ) =>
		path?.EndsWith( ".shdrgrph", StringComparison.OrdinalIgnoreCase ) == true || IsFunctionFile( path );

	public static string Resolve( string path, bool projectOnly = true )
	{
		var full = Path.GetFullPath( path, Project.Current.GetAssetsPath() );
		if ( !IsGraphFile( full ) )
			throw new ArgumentException( "Choose a .shdrgrph graph or .shdrfunc function." );
		if ( projectOnly && !IsProjectAsset( full ) )
			throw new ArgumentException( "Choose a graph in the project's Assets folder." );
		return full;
	}

	// Hash the decoded text so a change in file encoding alone keeps the same revision.
	public static string Revision( string text )
	{
		if ( text.Length > 256 ) return Revision( new StringReader( text ) );
		var utf8 = Encoding.UTF8;
		Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
		Span<byte> bytes = stackalloc byte[utf8.GetMaxByteCount( text.Length )];
		SHA256.HashData( bytes[..utf8.GetBytes( text, bytes )], digest );
		return Convert.ToHexString( digest );
	}

	private static string Revision( TextReader reader )
	{
		using var hash = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		var encoder = Encoding.UTF8.GetEncoder();
		Span<char> chars = stackalloc char[2048];
		Span<byte> bytes = stackalloc byte[Encoding.UTF8.GetMaxByteCount( chars.Length )];
		int count;
		do
		{
			count = reader.Read( chars );
			// The encoder carries a surrogate pair across reads and flushes the last character at EOF.
			var encoded = encoder.GetBytes( chars[..count], bytes, flush: count == 0 );
			hash.AppendData( bytes[..encoded] );
		} while ( count > 0 );
		return Convert.ToHexString( hash.GetHashAndReset() );
	}

	internal sealed record GraphFile( string Revision, GraphDocument Document )
	{
		internal SavedOutput Output { get; init; }
	}

	// Editors can replace an asset while a worker is reading the previous revision.
	private static FileStream OpenSnapshot( string path ) =>
		File.Open( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );

	private static StreamReader OpenReader( string path ) => new( OpenSnapshot( path ) );

	// A tab owns both outputs. Check the decoded contents even when an external editor
	// preserves the timestamp, and allow a missing shader to be generated again.
	internal sealed record FileRevision( string Graph, string Shader );

	internal static FileRevision ReadRevisions( string path, string graph )
	{
		var surface = path.EndsWith( ".shdrgrph", StringComparison.OrdinalIgnoreCase );
		return new( graph, surface ? ReadRevision( Path.ChangeExtension( path, ".shader" ) ) : null );
	}

	private static string ReadRevision( string path )
	{
		if ( !File.Exists( path ) ) return null;
		using var reader = OpenReader( path );
		return Revision( reader );
	}

	// Capture the file approved in the picker before yielding. Hash large destinations off the UI thread.
	internal static async Task<FileRevision> DestinationRevision( string path )
	{
		if ( !File.Exists( path ) ) return null;
		using var reader = OpenReader( path );
		return await Task.Run( () => ReadRevisions( path, Revision( reader ) ) );
	}

	// Shader generation only needs the graph topology, independent of canvas layout.
	internal static GraphDocument ReadShaderGraph( string path ) => GraphDocument.Parse( ReadAsset( path ), prepareLayout: false );

	// Parse and hash the same UTF-8 snapshot. Only older encodings need a text round trip.
	internal static ReadOnlyMemory<byte> ReadAsset( string path )
	{
		using var file = OpenSnapshot( path );
		var bytes = GC.AllocateUninitializedArray<byte>( checked((int)file.Length) );
		file.ReadExactly( bytes );
		if ( !System.Text.Unicode.Utf8.IsValid( bytes ) )
		{
			// UTF-16 and UTF-32 byte order marks are invalid UTF-8. Let StreamReader detect them.
			using var reader = new StreamReader( new MemoryStream( bytes ) );
			return Encoding.UTF8.GetBytes( reader.ReadToEnd() );
		}
		return bytes.AsSpan().StartsWith( Encoding.UTF8.Preamble ) ? bytes.AsMemory( Encoding.UTF8.Preamble.Length ) : bytes;
	}

	internal static GraphFile Load( string path, bool placeNodes = true, bool resumeHistory = false )
	{
		var asset = ReadAsset( path );
		var revision = AssetRevision( asset );
		if ( resumeHistory && TakeRecent( path, revision ) is {} recent ) return recent;
		var document = GraphDocument.Parse( asset );
		if ( placeNodes )
		{
			var missing = document.NodeModels.Where( n => !n.HasPosition ).ToArray();
			// Some generators write an explicit zero for every node instead of leaving
			// the layout blank. A single authored offset makes the layout authoritative.
			if ( missing.Length == 0 && document.NodeCount > 1 &&
				document.NodeModels.All( n => n.Position == Vector2.Zero && n.GroupId == null && n.Kind != "CommentNode" ) )
				missing = document.NodeModels.ToArray();
			if ( missing.Length > 0 ) GraphLayout.PlaceNodes( document, missing );
		}
		return new( revision, document );
	}

	// The editor thread orders opens and saves per path. A failed replacement leaves the
	// previous graph readable, so only the writer observes its exception.
	private static readonly Dictionary<string, Task> publishing = new( StringComparer.OrdinalIgnoreCase );

	internal static Task PendingWrite( string path ) => publishing.GetValueOrDefault( path );

	internal static bool IsMountedImagePath( string image )
	{
		if ( Path.IsPathRooted( image ) || image.Contains( ':' ) ) return false;
		foreach ( var segment in image.AsSpan().SplitAny( "/\\" ) )
			if ( image.AsSpan( segment ) is ".." ) return false;
		return true;
	}

	/// <summary>Mounted images may be source files, packaged textures, or named runtime textures.</summary>
	internal static async ValueTask<ImagePick> LoadImagePick( string image )
	{
		image = image?.Trim().Replace( '\\', '/' ) ?? "";
		if ( image.Length == 0 ) return new( "", "TextureSampler" );
		if ( Sandbox.Mounting.MountUtility.IsMountPath( image ) )
			throw new ArgumentException( "Mounted game textures cannot be compiled into a material. Choose a project or package texture." );
		if ( !IsMountedImagePath( image ) || !ImageExists( image, out var texture ) )
			throw new ArgumentException( $"Choose an existing mounted image. Could not resolve '{image}'." );
		if ( texture is not { IsLoaded: true } )
			texture = await LoadTextureAsync( image );
		if ( ImageTypeError( texture, image ) is {} error ) throw new ArgumentException( error );
		return new( image, ImageKind( texture ) );
	}

	// The file loader decodes still images before its first await. Keep that work off the editor
	// thread. Animated images and packaged resources go through their normal engine loaders.
	internal static Task<Texture> LoadTextureAsync( string path )
	{
		Task<Texture> Load() => Texture.LoadFromFileSystemAsync( path, FileSystem.Mounted, false );
		return Path.GetExtension( path ).ToLowerInvariant() switch
		{
			".png" or ".jpg" or ".jpeg" or ".tga" or ".exr" or ".pfm" => Task.Run( Load ),
			_ => Load()
		};
	}

	internal readonly record struct ImagePick( string Path, string Kind )
	{
		internal string DimensionError( string node ) => Path.Length > 0 && Kind != NodeCatalog.ImageKind( node )
			? $"Choose a {NodeCatalog.ImageKind( node )} image for '{Path}'." : null;
	}

	internal static string TextureError( Texture texture, string path, string kind ) =>
		ImageTypeError( texture, path ) ?? new ImagePick( path, ImageKind( texture ) ).DimensionError( kind );

	private static string ImageTypeError( Texture texture, string path )
	{
		if ( texture == null || texture.IsError ) return $"Could not load texture '{path}'.";
		if ( texture.IsArray && texture.IsCube ) return $"'{path}' is a cubemap array. Choose a single cube or a 2D array.";
		return null;
	}

	// A cached or runtime texture needs no filesystem search through mounted packages.
	internal static bool ImageExists( string path, out Texture texture )
	{
		texture = ResourceLibrary.Get<Texture>( path );
		return texture is { IsValid: true, IsError: false } || FileSystem.Mounted.FileExists( path ) ||
			(path.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) && FileSystem.Mounted.FileExists( path + "_c" ));
	}

	// One snapshot per document. Functions are resolved from disk during generation, so callers
	// with external dependencies regenerate on save even if their own history is unchanged.
	internal sealed record SavedOutput( FileRevision Files, long Version, string Shader, int CompilerGeneration, IReadOnlyDictionary<string, string> FunctionRevisions )
	{
		internal string Revision => Files.Graph;
		internal SavedOutput Cacheable => FunctionRevisions == null ? this : null;
		internal SavedOutput WithDocument( byte[] asset, long version ) => this with { Files = new( AssetRevision( asset ), Files.Shader ), Version = version };
		internal bool CanReuse( string expected, long? version = null ) =>
			Revision == expected && (!version.HasValue || Version == version) && CompilerGeneration == compilerGeneration;
	}
	// Both the loader and writer supply UTF-8 without a byte order mark.
	internal static string AssetRevision( ReadOnlyMemory<byte> asset ) => Convert.ToHexString( SHA256.HashData( asset.Span ) );

	internal static int CompilerGeneration => compilerGeneration;
	private static volatile int compilerGeneration;
	[EditorEvent.Hotload]
	private static void InvalidateOutputs()
	{
		lock ( writeLock ) compilerGeneration++;
		lock ( recent ) recent.Clear();
	}

	/// <summary>Publish the graph and its generated surface together. Function graphs are compiled by their callers.</summary>
	public static SavedOutput Save( string path, GraphDocument graph, FileRevision expected, SavedOutput cached = null, long? reuseFromVersion = null )
	{
		var changed = SaveFiles( path, graph, expected, out var output, cached, reuseFromVersion );
		if ( changed.Graph != null ) ShaderGraphWindow.InvalidateLoad( path );
		_ = RegisterChanges( changed );
		return output;
	}

	// A private document can be serialized and published in one worker job. Always check
	// the files on disk, even when the document and shader are both unchanged in memory.
	private static Changes SaveFiles( string path, GraphDocument graph, FileRevision expected,
		out SavedOutput output, SavedOutput cached = null, long? reuseFromVersion = null )
	{
		var version = graph.History.Version;
		output = cached;
		byte[] asset = null;
		if ( cached?.CanReuse( expected?.Graph, version ) != true )
		{
			asset = graph.SerializeUtf8();
			output = reuseFromVersion is {} previous && cached?.CanReuse( expected?.Graph, previous ) == true
				? cached.WithDocument( asset, version )
				: Prepare( path, asset, version, graph );
		}
		return PublishFiles( path, expected, asset, output );
	}

	internal static SavedOutput Prepare( string path, ReadOnlyMemory<byte> asset, long version, IShaderGraph graph )
	{
		// Generation runs on a worker. An editor hotload can replace node definitions mid-traversal.
		var generation = compilerGeneration;
		Dictionary<string, string> revisions = null;
		GraphDocument ReadFunction( string dependency )
		{
			var source = ReadAsset( dependency );
			(revisions ??= new( StringComparer.OrdinalIgnoreCase )).Add( dependency, AssetRevision( source ) );
			return GraphDocument.Parse( source, prepareLayout: false );
		}

		var compiler = new SurfaceCompiler( graph ) { ReadFunction = ReadFunction };
		string shader = null;
		if ( path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
			compiler.ValidateFunction( path, allowEmptyOutputs: true );
		else
			shader = compiler.Generate( SurfaceName( Path.ChangeExtension( path, ".shader" ) ) );
		var files = new FileRevision( AssetRevision( asset ), shader == null ? null : Revision( shader ) );
		return new( files, version, shader, generation, revisions );
	}

	internal static void CheckCopyPath( string source, string destination )
	{
		var extension = Path.GetExtension( source );
		if ( !destination.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( $"Use a {extension} filename." );
	}

	/// <summary>A new graph has no live edits. Generate off-thread and register the files on the editor thread.</summary>
	internal static async Task<string> CreateAsync( string path, GraphDocument graph, FileRevision expected = null )
	{
		SavedOutput output = null;
		await PublishAsync( path, () => SaveFiles( path, graph, expected, out output ) );
		return output.Revision;
	}

	// Capture only the root. A saved shader must use published functions, even if a draft is open.
	internal static Task<(byte[] Asset, SavedOutput Output)> PrepareAsync( GraphPage page, string path, long version, SavedOutput reusable = null )
	{
		if ( reusable?.Version == version ) return Task.FromResult<(byte[], SavedOutput)>( (null, reusable) );
		var file = page.Document.CaptureAsset();
		var graph = reusable == null ? page.CaptureCompilerInput() : null;
		return Task.Run( () =>
		{
			var asset = file.SerializeUtf8();
			var output = reusable?.WithDocument( asset, version ) ?? Prepare( path, asset, version, graph );
			return (asset, output);
		} );
	}

	/// <summary>Snapshot the tab before yielding. Compile using the destination's surface name.</summary>
	internal static async Task<FileRevision> SaveAs( GraphPage page, string destination, FileRevision expected )
	{
		CheckCopyPath( page.FilePath, destination );
		var (asset, output) = await PrepareAsync( page, destination, 0 );
		if ( !page.IsOpen ) return null;
		if ( expected != null ) ShaderGraphWindow.CheckDestination( destination );
		else if ( ShaderGraphWindow.FindOpenGraph( destination ) != null ) throw new IOException( "Close the destination graph before replacing it." );
		await PublishAsync( destination, expected, asset, output );
		return output.Files;
	}

	// Only asset registration needs the editor thread. Even a small file replacement can block for a frame.
	internal static Task PublishAsync( string path, FileRevision expected, byte[] asset, SavedOutput prepared ) =>
		PublishAsync( path, () => PublishFiles( path, expected, asset, prepared ) );

	private static Task PublishAsync( string path, Func<Changes> publish ) =>
		QueueWrite( path, async () => await RegisterChanges( await Task.Run( publish ) ) );

	private static async Task QueueWrite( string path, Func<Task> write )
	{
		// Queue the write before yielding so a new open waits for every save already requested.
		var previous = PendingWrite( path );
		var finished = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		publishing[path] = finished.Task;
		try
		{
			if ( previous != null ) await previous;
			else ShaderGraphWindow.InvalidateLoad( path );
			await write();
		}
		finally
		{
			if ( PendingWrite( path ) == finished.Task ) publishing.Remove( path );
			finished.SetResult();
		}
	}

	private static Task RegisterChanges( Changes changed )
	{
		if ( changed.Shader != null ) Register( changed.Shader );
		if ( changed.Graph != null ) Register( changed.Graph );
		return RebuildCallers( changed );
	}

	private static Changes PublishFiles( string path, FileRevision expected, byte[] asset, SavedOutput prepared, string graphBackup = null )
	{
		// Checkpoints are private snapshots. Only WriteRecovery may replace them.
		if ( GraphRecovery.IsCopy( path ) ) throw new IOException( "Choose a destination outside the recovery folder using Save As." );
		var sibling = Path.ChangeExtension( path, ".shader" );
		var graphChanged = expected?.Graph != prepared.Revision;
		bool shaderChanged;
		ReadOnlyMemory<byte> previous = default;
		lock ( writeLock )
		{
			if ( prepared.CompilerGeneration != compilerGeneration )
				throw new IOException( "The shader compiler reloaded during this save. Save again to use the current node definitions." );
			CheckRevision( path, expected?.Graph );
			// A different save may have published a function while this caller compiled.
			if ( prepared.FunctionRevisions != null )
				foreach ( var (dependency, expectedRevision) in prepared.FunctionRevisions )
				{
					if ( !MatchesRevision( dependency, expectedRevision ) )
						throw new IOException( $"'{Path.GetFileName( dependency )}' changed during compilation. Save the graph again." );
				}

			var diskShader = prepared.Shader == null ? null : ReadRevision( sibling );
			shaderChanged = diskShader != prepared.Files.Shader;
			if ( shaderChanged && diskShader != null && diskShader != expected?.Shader )
				throw new IOException( expected == null
					? $"A shader named '{Path.GetFileName( sibling )}' already exists. Choose another graph name."
					: $"'{Path.GetFileName( sibling )}' changed on disk. Review it before reopening the graph or use Save As." );

			if ( graphChanged && expected != null && path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
				previous = ReadAsset( path );

			// Keep the original file until both replacements succeed, including its encoding and timestamps.
			var backup = shaderChanged && diskShader != null && graphChanged ? TemporaryPath( sibling ) : null;
			if ( shaderChanged ) ReplaceFile( sibling, temp => File.WriteAllText( temp, prepared.Shader ), diskShader != null, backup );
			try
			{
				if ( graphChanged ) ReplaceFile( path, temp => File.WriteAllBytes( temp, asset ), expected != null, graphBackup );
			}
			catch
			{
				if ( shaderChanged )
				{
					if ( backup == null ) File.Delete( sibling );
					else RestoreBackup( backup, sibling );
				}
				throw;
			}
			if ( backup != null ) File.Delete( backup );
		}
		return new( graphChanged ? path : null, shaderChanged ? sibling : null, previous );
	}

	/// <summary>The engine generates a game C# class per surface. Distinguish equally named files in different folders.</summary>
	public static string SurfaceName( string path )
	{
		var root = Project.Current.GetAssetsPath();
		var relative = Path.GetRelativePath( root, Path.GetFullPath( path, root ) ).Replace( Path.DirectorySeparatorChar, '/' );
		var name = string.Concat( Path.GetFileNameWithoutExtension( path ).Where( char.IsAsciiLetterOrDigit ) );
		return $"Graph_{name}_{Revision( relative.ToLowerInvariant() )[..12]}";
	}

	// Only registration needs the editor thread. The revision check and replacement stay under one lock.
	internal static async Task<string> ExportShaderAsync( string path, string expected, Func<string> generate, bool projectOnly = true )
	{
		path = ExportPath( path, projectOnly );
		var revision = await Task.Run( () => WriteExport( path, generate(), expected ) );
		if ( revision != expected ) Register( path );
		return revision;
	}

	public static string ExportShader( string path, string source, string expected )
	{
		path = ExportPath( path, true );
		var revision = WriteExport( path, source, expected );
		if ( revision != expected ) Register( path );
		return revision;
	}

	private static string ExportPath( string path, bool projectOnly )
	{
		path = Path.GetFullPath( path, Project.Current.GetAssetsPath() );
		if ( !string.Equals( Path.GetExtension( path ), ".shader", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( "Choose a .shader filename." );
		if ( projectOnly && !IsProjectAsset( path ) )
			throw new ArgumentException( "Choose a shader in the project's Assets folder." );
		return path;
	}

	private static string WriteExport( string path, string source, string expected )
	{
		var revision = Revision( source );
		lock ( writeLock )
		{
			CheckRevision( path, expected );
			if ( revision == expected ) return revision;
			ReplaceFile( path, temp => File.WriteAllText( temp, source ), expected != null );
		}
		return revision;
	}

	internal static void CheckRevision( string path, string expected )
	{
		if ( expected == null )
		{
			if ( File.Exists( path ) ) throw new IOException( $"'{Path.GetFileName( path )}' already exists." );
			return;
		}
		if ( !MatchesRevision( path, expected ) )
			throw new IOException( $"'{Path.GetFileName( path )}' changed. Read its current revision before replacing it." );
	}

	private static bool MatchesRevision( string path, string expected )
	{
		using var reader = OpenReader( path );
		return Revision( reader ) == expected;
	}

	// Both files are already on disk. A failed notification must not roll back tab history
	// or prevent the other file from reaching the asset browser.
	private static void Register( string path )
	{
		try
		{
			if ( !IsProjectAsset( path ) || AssetSystem.RegisterFile( path ) != null ) return;
			Log.Warning( $"Saved {path}, but the asset browser did not recognize it." );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Saved {path}, but asset registration failed: {e.Message}" );
		}
	}

	private static string TemporaryPath( string path ) => path + "." + Guid.NewGuid().ToString( "N" ) + ".tmp";

	private static void RestoreBackup( string backup, string path )
	{
		// On Windows the original reader follows the backup. ReplaceFile needs an unopened source.
		var temp = TemporaryPath( path );
		try
		{
			File.Copy( backup, temp );
			if ( File.Exists( path ) ) File.Replace( temp, path, null );
			else File.Move( temp, path );
			File.Delete( backup );
		}
		finally { File.Delete( temp ); }
	}

	internal static bool WriteRecovery( string path, GraphDocument.AssetSnapshot asset )
	{
		try
		{
			ReplaceFile( path, temp => File.WriteAllBytes( temp, asset.SerializeUtf8() ), File.Exists( path ) );
			return true;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Could not write recovery file {path}: {e.Message}" );
			return false;
		}
	}

	private static void ReplaceFile( string path, Action<string> write, bool overwrite, string backup = null )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		var temp = TemporaryPath( path );
		try
		{
			write( temp );
			// Windows permits replacement while a snapshot reader still holds the old file open.
			if ( overwrite ) File.Replace( temp, path, backup );
			else File.Move( temp, path );
		}
		catch ( IOException ) when ( backup != null && File.Exists( backup ) && !File.Exists( path ) )
		{
			// Windows can move the original to the backup before the replacement fails.
			// Move it back without overwriting a file created in the meantime.
			try { File.Move( backup, path ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				throw new IOException( $"Could not restore '{path}'. The original file is backed up at '{backup}'.", e );
			}
			throw;
		}
		finally { File.Delete( temp ); }
	}
}
