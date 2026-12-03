using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace Editor;

/// <summary>
/// A v1 pack in the Steam cache. Paths in its file list are relative to the authored root.
/// </summary>
public sealed class AssetPackInstall
{
	/// <summary>
	/// An authored file and the selectable asset it belongs to.
	/// </summary>
	public sealed record Entry( string Path, string Owner );

	/// <summary>
	/// Content fingerprints for a single destination review. A missing local fingerprint means a new file.
	/// </summary>
	public sealed record FileReview( Entry Entry, string Incoming, string Local, long Size )
	{
		/// <summary>
		/// Whether the destination contains different bytes.
		/// </summary>
		public bool Conflict => Local is not null && Local != Incoming;
	}

	/// <summary>
	/// Relative path recorded by the publisher.
	/// </summary>
	public string Root { get; }

	/// <summary>
	/// Every file under the pack root, including sidecars and compiled-only assets.
	/// </summary>
	public IReadOnlyList<Entry> Files { get; }

	readonly string source;
	readonly string assets;
	static readonly SemaphoreSlim copyLock = new( 1 );

	AssetPackInstall( string source, string assets, string root, Entry[] files )
	{
		this.source = source;
		this.assets = assets;
		Root = root;
		Files = files;
	}

	/// <summary>
	/// Reads the registered asset types on the editor thread, then scans the published subtree in the background.
	/// </summary>
	public static Task<AssetPackInstall> OpenAsync( string cache, string assets, CancellationToken token )
	{
		var compiledExtensions = AssetPackContent.GetCompiledExtensions();
		return Task.Run( () => Open( cache, assets, token, compiledExtensions ), token );
	}

	static AssetPackInstall Open( string cache, string assets, CancellationToken token, ILookup<string, string> compiledExtensions )
	{
		cache = Path.GetFullPath( cache );
		assets = Path.GetFullPath( assets );
		AssetPackPaths.CheckDirectory( cache );
		AssetPackPaths.CheckDirectory( assets );
		var manifest = AssetPackPaths.Resolve( cache, "assetpack.json", false, true );
		using var stream = File.OpenRead( manifest );
		using var json = JsonDocument.Parse( stream );
		var doc = json.RootElement;
		if ( doc.ValueKind != JsonValueKind.Object || !doc.TryGetProperty( "Version", out var version )
			|| version.ValueKind != JsonValueKind.Number || !version.TryGetInt32( out var number ) || number != 1
			|| !doc.TryGetProperty( "Root", out var rootNode ) || rootNode.ValueKind != JsonValueKind.String )
			throw new InvalidDataException( "Expected a v1 assetpack.json with Version and Root." );

		var root = rootNode.GetString();
		var source = AssetPackPaths.Resolve( cache, "Assets/" + root, true, true );
		var files = new SortedSet<string>( StringComparer.Ordinal );
		var directories = new Stack<string>();
		directories.Push( source );
		while ( directories.TryPop( out var directory ) )
		{
			var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var entry in new DirectoryInfo( directory ).EnumerateFileSystemInfos() )
			{
				token.ThrowIfCancellationRequested();
				AssetPackPaths.ValidateName( entry.Name );
				if ( entry.Attributes.HasFlag( FileAttributes.ReparsePoint ) || !names.Add( entry.Name ) )
					throw new IOException( $"Linked or aliased pack entry '{entry.FullName}'." );

				if ( entry is DirectoryInfo ) directories.Push( entry.FullName );
				else files.Add( Path.GetRelativePath( source, entry.FullName ).Replace( '\\', '/' ) );
			}
		}

		var shipped = files.ToHashSet( StringComparer.OrdinalIgnoreCase );
		string Owner( string path )
		{
			if ( !path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) ) return path;
			return AssetPackContent.FindSidecarOwner( path, shipped, compiledExtensions ) ?? path;
		}

		return new( source, assets, root, files.Select( x => new Entry( x, Owner( x ) ) ).ToArray() );
	}

	/// <summary>
	/// Compares every file in the pack against the destination, preserving the local folder's publishing identity.
	/// </summary>
	public IReadOnlyList<FileReview> Review( string destination, CancellationToken token )
	{
		AssetPackPaths.CheckDirectory( assets );
		AssetPackPaths.CheckDirectory( source );
		var relative = AssetPackPaths.RelativeDestination( assets, destination );
		var result = new List<FileReview>( Files.Count );
		foreach ( var file in Files )
		{
			token.ThrowIfCancellationRequested();
			var target = ResolveTarget( relative, file.Path );
			result.Add( ReviewFile( file, target, token ) );
		}

		return result;
	}

	string ResolveTarget( string relative, string file )
	{
		return AssetPackPaths.Resolve( assets, relative.Length == 0 ? file : relative + "/" + file, false, false );
	}

	FileReview ReviewFile( Entry file, string target, CancellationToken token )
	{
		var local = LocalHash( target, token );
		using var input = OpenIncoming( file, target );
		return new( file, Hash( input, token ), local, input.Length );
	}

	Stream OpenIncoming( Entry file, string target )
	{
		var path = AssetPackPaths.Resolve( source, file.Path, false, true );
		var folderInfo = Path.GetFileName( path ).Equals( ".folderinfo", StringComparison.OrdinalIgnoreCase );
		if ( !folderInfo && !path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) ) return File.OpenRead( path );

		var bytes = File.ReadAllBytes( path );
		var json = AssetPackContent.ReadMetadata( bytes, file.Path, required: folderInfo || file.Owner != file.Path );
		if ( json is null ) return new MemoryStream( bytes );

		var changed = AssetPackContent.RemovePublishingMetadata( json, folderInfo );
		if ( folderInfo && File.Exists( target ) )
		{
			var local = AssetPackContent.ReadMetadata( File.ReadAllBytes( target ), target );
			foreach ( var pair in local )
			{
				if ( !pair.Key.Equals( "WorkshopId", StringComparison.OrdinalIgnoreCase ) ) continue;

				json[pair.Key] = pair.Value?.DeepClone();
				changed = true;
			}
		}

		return new MemoryStream( changed ? JsonSerializer.SerializeToUtf8Bytes( json ) : bytes );
	}

	static string Hash( Stream stream, CancellationToken token, Stream copy = null )
	{
		using var hash = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent( 81920 );
		try
		{
			int count;
			while ( (count = stream.Read( buffer )) > 0 )
			{
				token.ThrowIfCancellationRequested();
				hash.AppendData( buffer, 0, count );
				copy?.Write( buffer, 0, count );
			}

			return Convert.ToHexString( hash.GetHashAndReset() );
		}
		finally
		{
			System.Buffers.ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	static string LocalHash( string target, CancellationToken token )
	{
		if ( !File.Exists( target ) ) return null;
		using var stream = File.OpenRead( target );
		return Hash( stream, token );
	}

	/// <summary>
	/// Commits reviewed changes, rechecking fingerprints before replacement and restoring completed writes on failure.
	/// </summary>
	public void Copy( string destination, IReadOnlyList<FileReview> review, IReadOnlySet<string> replace, CancellationToken token, Action<int> copied = null )
	{
		copyLock.Wait( token );
		try
		{
			CopyReviewed( destination, review, replace, token, copied );
		}
		finally
		{
			copyLock.Release();
		}
	}

	void CopyReviewed( string destination, IReadOnlyList<FileReview> review, IReadOnlySet<string> replace, CancellationToken token, Action<int> copied )
	{
		AssetPackPaths.CheckDirectory( assets );
		AssetPackPaths.CheckDirectory( source );
		var relative = AssetPackPaths.RelativeDestination( assets, destination );
		var pending = review.Where( x => x.Local != x.Incoming && (!x.Conflict || replace.Contains( x.Entry.Path )) ).ToArray();
		if ( pending.Length == 0 ) return;

		// Stage on the project volume so moving each reviewed file into place is atomic.
		var stage = Path.Combine( Directory.GetParent( assets ).FullName, $".assetpack-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( stage );
		var created = new Stack<string>();
		var committed = new Stack<(string Target, string Backup, string Incoming)>();
		var keepBackups = false;
		string Target( FileReview file ) => ResolveTarget( relative, file.Entry.Path );
		try
		{
			for ( var i = 0; i < pending.Length; i++ )
			{
				token.ThrowIfCancellationRequested();
				var file = pending[i];
				var target = Target( file );
				using var input = OpenIncoming( file.Entry, target );
				using var output = File.Open( Path.Combine( stage, i.ToString() ), FileMode.CreateNew );
				if ( Hash( input, token, output ) != file.Incoming || LocalHash( target, token ) != file.Local )
					throw new IOException( $"'{file.Entry.Path}' changed. Review the files again." );
			}

			void CreateParents( string directory )
			{
				if ( Directory.Exists( directory ) ) return;
				CreateParents( Path.GetDirectoryName( directory ) );
				Directory.CreateDirectory( directory );
				created.Push( directory );
			}

			for ( var i = 0; i < pending.Length; i++ )
			{
				token.ThrowIfCancellationRequested();
				AssetPackPaths.CheckDirectory( assets );
				var file = pending[i];
				var target = Target( file );
				CreateParents( Path.GetDirectoryName( target ) );
				var staged = Path.Combine( stage, i.ToString() );
				string backup = null;
				if ( file.Local is null )
				{
					File.Move( staged, target );
				}
				else
				{
					if ( LocalHash( target, token ) != file.Local ) throw new IOException( $"'{file.Entry.Path}' changed. Review the files again." );
					backup = staged + ".backup";
					File.Replace( staged, target, backup );
				}

				committed.Push( (target, backup, file.Incoming) );
				if ( backup is not null && LocalHash( backup, token ) != file.Local )
					throw new IOException( $"'{file.Entry.Path}' changed during installation." );

				copied?.Invoke( i + 1 );
			}

			token.ThrowIfCancellationRequested();
		}
		catch
		{
			while ( committed.TryPop( out var write ) )
			{
				try
				{
					AssetPackPaths.CheckDirectory( assets );
					AssetPackPaths.Resolve( assets, Path.GetRelativePath( assets, write.Target ).Replace( '\\', '/' ), false, true );
					if ( LocalHash( write.Target, default ) != write.Incoming ) throw new IOException( "File changed during rollback." );
					if ( write.Backup is null ) File.Delete( write.Target );
					else File.Replace( write.Backup, write.Target, null );
				}
				catch ( Exception )
				{
					keepBackups = true;
				}
			}

			foreach ( var directory in created )
			{
				AssetPackPaths.CheckDirectory( directory );
				if ( !Directory.EnumerateFileSystemEntries( directory ).Any() ) Directory.Delete( directory );
			}

			if ( keepBackups ) throw new IOException( $"Some files changed during recovery. Backups are in '{stage}'." );
			throw;
		}
		finally
		{
			if ( !keepBackups ) Directory.Delete( stage, true );
		}
	}
}
