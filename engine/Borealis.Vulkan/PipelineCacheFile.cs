using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace Borealis.Vulkan;

/// <summary>
/// Stores a pipeline cache per GPU, driver and cache UUID. The payload length and checksum detect corruption,
/// and replacing the file by rename preserves the previous cache if writing fails.
/// </summary>
internal static class PipelineCacheFile
{
	const uint Magic = 0x43505242; // "BRPC"
	const uint Version = 3;

	// Its checksum didn't fold, so flipped top bits still go unseen in one. Read all the same, so nobody's cache is
	// rebuilt; the next save writes the current version
	const uint UnfoldedVersion = 2;
	const int HeaderSize = 24;

	/// <summary>Maximum cache payload size in bytes.</summary>
	public const int MaxBytes = 1 << 30;

	/// <summary>The file for a device: <c>vendor-device-driver-uuid.bin</c> in <paramref name="folder"/>.</summary>
	public static string PathFor( string folder, uint vendor, uint device, uint driver, ReadOnlySpan<byte> uuid ) => Path.Combine( folder, $"{vendor:x4}-{device:x4}-{driver:x8}-{Convert.ToHexStringLower( uuid )}.bin" );

	/// <summary>The cache data saved at <paramref name="path"/>, or null when there's none or it's damaged.</summary>
	public static byte[] Load( string path )
	{
		byte[] data = null;
		Load( path, payload => data = payload.ToArray(), out _ );
		return data;
	}

	/// <summary>
	/// Pass the validated file contents directly to the driver while mapped. For a damaged or unreadable
	/// one, <paramref name="problem"/> says how (<c>checksum mismatch</c>). A missing file, or one of a version that isn't read,
	/// isn't a problem: the cache is made anew.
	/// </summary>
	public static unsafe bool Load( string path, Action<ReadOnlySpan<byte>> use, out string problem, int generation = 0 )
	{
		problem = null;
		bool invoking = false;
		try
		{
			if ( !File.Exists( path ) ) return false;

			using var stream = File.OpenRead( path );
			Span<byte> header = stackalloc byte[HeaderSize];
			if ( stream.ReadAtLeast( header, HeaderSize, throwOnEndOfStream: false ) != HeaderSize ) return Damaged( "truncated header", out problem );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Magic ) return Damaged( "not a pipeline cache file", out problem );
			var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
			if ( version != Version && version != UnfoldedVersion ) return false;
			if ( BinaryPrimitives.ReadInt32LittleEndian( header[20..] ) != generation ) return false;

			var length = BinaryPrimitives.ReadUInt32LittleEndian( header[8..] );
			if ( length > MaxBytes || length != stream.Length - HeaderSize ) return Damaged( "size mismatch", out problem );

			using var map = MemoryMappedFile.CreateFromFile( stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true );
			using var view = map.CreateViewAccessor( 0, stream.Length, MemoryMappedFileAccess.Read );
			byte* start = null;
			view.SafeMemoryMappedViewHandle.AcquirePointer( ref start );
			try
			{
				var payload = new ReadOnlySpan<byte>( start + HeaderSize, (int)length );
				var checksum = Checksum( payload, fold: version != UnfoldedVersion );
				if ( checksum != BinaryPrimitives.ReadUInt64LittleEndian( header[12..] ) ) return Damaged( "checksum mismatch", out problem );

				invoking = true;
				use( payload );
				return true;
			}
			finally
			{
				view.SafeMemoryMappedViewHandle.ReleasePointer();
			}
		}
		catch ( Exception e ) when ( !invoking && e is IOException or UnauthorizedAccessException )
		{
			return Damaged( $"unreadable ({e.GetType().Name})", out problem );
		}
	}

	static bool Damaged( string how, out string problem )
	{
		problem = how;
		return false;
	}

	/// <summary>Write <paramref name="data"/> to <paramref name="path"/> through a temporary file; false if it couldn't.</summary>
	public static bool Save( string path, ReadOnlySpan<byte> data, int generation = 0 )
	{
		if ( data.IsEmpty || data.Length > MaxBytes ) return false;

		var temporary = $"{path}.{Environment.ProcessId}.tmp";
		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			Span<byte> header = stackalloc byte[HeaderSize];
			BinaryPrimitives.WriteUInt32LittleEndian( header, Magic );
			BinaryPrimitives.WriteUInt32LittleEndian( header[4..], Version );
			BinaryPrimitives.WriteUInt32LittleEndian( header[8..], (uint)data.Length );
			BinaryPrimitives.WriteUInt64LittleEndian( header[12..], Checksum( data ) );
			BinaryPrimitives.WriteInt32LittleEndian( header[20..], generation );

			// Through the handle, not a stream: a stream's buffer would be a managed allocation on every save
			using ( var file = File.OpenHandle( temporary, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, HeaderSize + (long)data.Length ) )
			{
				RandomAccess.Write( file, header, 0 );
				RandomAccess.Write( file, data, HeaderSize );
			}

			File.Move( temporary, path, overwrite: true );
			return true;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			try
			{
				File.Delete( temporary );
			}
			catch ( Exception cleanup ) when ( cleanup is IOException or UnauthorizedAccessException )
			{
				// Left for the next save to overwrite
			}

			return false;
		}
	}

	/// <summary>
	/// 64-bit FNV-1a, eight bytes at a time, with the hash's top half folded into its bottom half at each step. The multiply
	/// only carries a change to higher bits: with no <paramref name="fold"/>, as in version 2, flipping the top bit of any two
	/// words cancels out and the damage goes unseen.
	/// </summary>
	public static ulong Checksum( ReadOnlySpan<byte> data, bool fold = true )
	{
		var hash = 0xcbf29ce484222325UL;
		var folded = fold ? ulong.MaxValue : 0UL;
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>( data );
		foreach ( var word in words )
		{
			hash = (hash ^ word) * 0x100000001b3UL;
			hash ^= (hash >> 32) & folded;
		}

		for ( int i = words.Length * 8; i < data.Length; i++ )
		{
			hash = (hash ^ data[i]) * 0x100000001b3UL;
			hash ^= (hash >> 32) & folded;
		}

		return hash;
	}
}
