using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// Thread-safe reader for Valve pak versions 1 and 2. An entry can hold preload bytes in the directory tree and
/// read the remaining data from the directory file (archive <c>0x7FFF</c>) or a numbered companion archive.
/// </summary>
public sealed class VpkFile : IContentPackage, IDisposable
{
	const uint Signature = 0x55AA1234;
	const ushort InDirectory = 0x7FFF;

	readonly record struct Entry( ushort Archive, uint Offset, uint Length, int PreloadOffset, ushort PreloadLength );

	readonly string path;
	readonly byte[] tree;
	readonly long dataStart;
	readonly Dictionary<string, Entry> entries = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<int, Stream> archives = new();
	readonly Func<string, Stream> openRead;
	readonly object sync = new();
	bool disposed;

	VpkFile( string path, Func<string, Stream> openRead, Func<string, string, bool> includeFolder = null )
	{
		this.path = path;
		this.openRead = openRead;
		using var file = openRead( path ) ?? throw new FileNotFoundException( "VPK directory not found", path );
		Span<byte> header = stackalloc byte[28];
		file.ReadExactly( header[..12] );
		if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Signature ) throw new InvalidDataException( $"{path} isn't a VPK" );

		var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
		var treeSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[8..] );
		var headerSize = version switch
		{
			1 => 12,
			2 => 28,
			_ => throw new InvalidDataException( $"{path}: VPK version {version} isn't supported" ),
		};

		if ( version == 2 ) file.ReadExactly( header[12..28] );
		if ( treeSize < 0 || (file.CanSeek && treeSize > file.Length - headerSize) )
			throw new InvalidDataException( $"{path}: invalid VPK tree size" );
		tree = GC.AllocateUninitializedArray<byte>( treeSize );
		file.ReadExactly( tree );
		dataStart = headerSize + treeSize;

		var position = 0;
		ReadOnlySpan<byte> Next()
		{
			var end = Array.IndexOf( tree, (byte)0, position );
			if ( end < 0 ) throw new InvalidDataException( $"{path}: directory tree runs off the end" );
			var text = tree.AsSpan( position, end - position );
			position = end + 1;
			return text;
		}

		bool hasPreload = false;
		Span<char> nameBuffer = stackalloc char[256];
		while ( Next() is { Length: > 0 } extensionBytes )
		{
			var extension = Encoding.UTF8.GetString( extensionBytes );
			var suffix = "." + extension;
			while ( Next() is { Length: > 0 } folderBytes )
			{
				var folder = Encoding.UTF8.GetString( folderBytes );
				if ( folder == " " ) folder = "";
				var include = includeFolder?.Invoke( extension, folder ) ?? true;
				while ( Next() is { Length: > 0 } nameBytes )
				{
					var at = tree.AsSpan( position );
					if ( at.Length < 18 ) throw new InvalidDataException( $"{path}: truncated VPK entry" );
					var preload = BinaryPrimitives.ReadUInt16LittleEndian( at[4..] );
					if ( preload > at.Length - 18 ) throw new InvalidDataException( $"{path}: truncated VPK preload" );
					var preloadOffset = position + 18;
					position = preloadOffset + preload;
					if ( !include ) continue;

					hasPreload |= preload != 0;
					if ( nameBytes.Length > nameBuffer.Length ) nameBuffer = new char[nameBytes.Length];
					var name = nameBuffer[..Encoding.UTF8.GetChars( nameBytes, nameBuffer )];
					var archive = BinaryPrimitives.ReadUInt16LittleEndian( at[6..] );
					var offset = BinaryPrimitives.ReadUInt32LittleEndian( at[8..] );
					var length = BinaryPrimitives.ReadUInt32LittleEndian( at[12..] );

					var full = string.Concat( folder, folder.Length == 0 ? "" : "/", name, suffix );
					entries[full] = new Entry( archive, offset, length, preloadOffset, preload );
				}
			}
		}

		// Split packages usually keep all payloads in the companion files.
		if ( !hasPreload ) tree = [];
	}

	/// <summary>Open a VPK's directory (the <c>_dir.vpk</c> of a split one).</summary>
	public static VpkFile Open( string path ) => new( Path.GetFullPath( path ),
		static file => new FileStream( file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess ) );

	/// <summary>Read the directory and companion archives through a caller-provided filesystem.</summary>
	internal static VpkFile Open( string path, Func<string, Stream> openRead, Func<string, string, bool> includeFolder = null )
		=> new( path, openRead, includeFolder );

	/// <summary>Every file's path.</summary>
	public IEnumerable<string> Files => entries.Keys;

	/// <summary>How many files it holds.</summary>
	public int Count => entries.Count;

	/// <summary>Whether it holds <paramref name="file"/>.</summary>
	public bool Contains( string file ) => entries.ContainsKey( Normalise( file ) );

	/// <summary>A file's bytes, or null when it isn't there.</summary>
	public byte[] Read( string file )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return null;

		var data = GC.AllocateUninitializedArray<byte>( checked(entry.PreloadLength + (int)entry.Length) );
		if ( entry.PreloadLength > 0 ) tree.AsSpan( entry.PreloadOffset, entry.PreloadLength ).CopyTo( data );
		if ( entry.Length == 0 ) return data;

		return ReadAt( entry, data.AsSpan( entry.PreloadLength ) ) ? data : null;
	}

	/// <summary>
	/// The first <paramref name="most"/> bytes of a file (all of it when it's shorter), or null when it isn't in the
	/// package.
	/// </summary>
	public byte[] ReadPrefix( string file, long most )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return null;

		var data = new byte[(int)Math.Min( entry.PreloadLength + (long)entry.Length, Math.Max( most, 0 ) )];
		return ReadPrefixInto( entry, data ) ? data : null;
	}

	/// <summary>
	/// Read a prefix into a pooled buffer, or return an empty buffer on a miss. Return the buffer with <see cref="ContentBuffers.Return"/>.
	/// </summary>
	public ContentBuffer ReadPrefixPooled( string file, long most )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return default;

		var length = (int)Math.Min( entry.PreloadLength + (long)entry.Length, Math.Max( most, 0 ) );
		var data = ContentBuffers.Rent( length );
		try
		{
			if ( ReadPrefixInto( entry, data.Span ) ) return data;
		}
		catch
		{
			ContentBuffers.Return( data );
			throw;
		}

		ContentBuffers.Return( data );
		return default;
	}

	bool ReadPrefixInto( Entry entry, Span<byte> into )
	{
		var preload = Math.Min( (int)entry.PreloadLength, into.Length );
		if ( preload > 0 ) tree.AsSpan( entry.PreloadOffset, preload ).CopyTo( into );
		return preload == into.Length || ReadAt( entry, into[preload..] );
	}

	// Positional reads let concurrent readers share an archive handle. Disposal can interrupt a read.
	bool ReadAt( Entry entry, Span<byte> into )
	{
		var stream = Archive( entry.Archive );
		if ( stream is null ) return false;
		var offset = (entry.Archive == InDirectory ? dataStart : 0) + entry.Offset;
		try
		{
			if ( stream is not FileStream file )
			{
				lock ( stream )
				{
					stream.Position = offset;
					stream.ReadExactly( into );
				}
				return true;
			}

			var handle = file.SafeFileHandle;
			while ( into.Length > 0 )
			{
				var read = RandomAccess.Read( handle, into, offset );
				if ( read <= 0 ) throw new EndOfStreamException( $"{path}: archive {entry.Archive} ends inside a file" );
				into = into[read..];
				offset += read;
			}
		}
		catch ( ObjectDisposedException )
		{
			return false;
		}

		return true;
	}

	Stream Archive( int index )
	{
		lock ( sync )
		{
			if ( disposed ) return null;
			if ( archives.TryGetValue( index, out var open ) ) return open;

			var file = index == InDirectory
				? path
				: path.EndsWith( "_dir.vpk", StringComparison.OrdinalIgnoreCase )
					? $"{path[..^"_dir.vpk".Length]}_{index:000}.vpk"
					: throw new InvalidDataException( $"{path} refers to archive {index} but isn't a split VPK's directory" );

			var stream = openRead( file );
			if ( stream is not null ) archives[index] = stream;
			return stream;
		}
	}

	static string Normalise( string file ) => file.Replace( '\\', '/' ).TrimStart( '/' );

	/// <summary>Close the archives it opened.</summary>
	public void Dispose()
	{
		lock ( sync )
		{
			disposed = true;
			foreach ( var handle in archives.Values ) handle.Dispose();
			archives.Clear();
		}
	}

	/// <inheritdoc/>
	public override string ToString() => $"{Path.GetFileName( path )} ({entries.Count} files)";
}
