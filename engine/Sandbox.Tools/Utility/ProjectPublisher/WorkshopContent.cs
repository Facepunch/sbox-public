using System;
using System.IO;
using System.Threading;

namespace Editor;

/// <summary>
/// The exact files supplied to Steam as item content, including generated files.
/// </summary>
public sealed class WorkshopContent
{
	/// <summary>
	/// A file's destination and size in the item. Compiled-only assets have no distributable source.
	/// </summary>
	public sealed record Entry( string Name, long Size, bool CompiledOnly )
	{
		internal byte[] Contents { get; init; }
		internal string Source { get; init; }
	}

	readonly Dictionary<string, Entry> entries = new( StringComparer.OrdinalIgnoreCase );
	internal string SourceRoot { get; init; }

	/// <summary>
	/// The files in the upload, keyed internally by their staged paths.
	/// </summary>
	public IReadOnlyCollection<Entry> Files => entries.Values;

	/// <summary>
	/// Total uncompressed size of the item content.
	/// </summary>
	public long Size { get; private set; }

	internal void Add( string path, string source, byte[] contents = null, bool compiledOnly = false, long? sourceLength = null )
	{
		path = path.Replace( '\\', '/' );
		if ( Path.IsPathRooted( path ) || path.Split( '/' ).Any( x => x is "" or "." or ".." ) )
			throw new IOException( $"Invalid Workshop file path '{path}'." );

		var size = contents?.LongLength ?? sourceLength ?? new FileInfo( source ).Length;
		entries.Add( path, new( path, size, compiledOnly ) { Source = source, Contents = contents } );
		Size += size;
	}

	/// <summary>
	/// Copy the files into <paramref name="folder"/> on the thread pool. <paramref name="copied"/> is called from there.
	/// </summary>
	internal Task StageAsync( string folder, CancellationToken cancel, Action<long> copied = null ) => Task.Run( async () =>
	{
		// Off the main thread, or every await waits for the next editor frame - a big map took ~30s to copy
		var buffer = new byte[1024 * 1024];
		foreach ( var file in Files )
		{
			cancel.ThrowIfCancellationRequested();
			var target = Path.Combine( folder, file.Name );
			Directory.CreateDirectory( Path.GetDirectoryName( target ) );

			if ( file.Contents is not null )
			{
				await File.WriteAllBytesAsync( target, file.Contents, cancel );
				copied?.Invoke( file.Size );
			}
			else
			{
				if ( SourceRoot is not null && !AssetPackContent.IsLocalPath( SourceRoot, file.Source ) )
					throw new IOException( $"'{file.Name}' moved outside the asset folder. Review the files again." );

				await using var input = File.OpenRead( file.Source );
				await using var output = File.Create( target );
				int read;
				while ( (read = await input.ReadAsync( buffer, cancel )) > 0 )
				{
					await output.WriteAsync( buffer.AsMemory( 0, read ), cancel );
					copied?.Invoke( read );
				}

				if ( output.Length != file.Size )
					throw new IOException( $"'{file.Name}' changed size. Review the files again." );
			}
		}
	}, cancel );
}
