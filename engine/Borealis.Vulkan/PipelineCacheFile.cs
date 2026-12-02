using System.Buffers.Binary;
using System.IO;

namespace Borealis.Vulkan;

/// <summary>
/// Stores a pipeline cache per GPU, driver and cache UUID. The payload length and checksum detect corruption,
/// and replacing the file by rename preserves the previous cache if writing fails.
/// </summary>
internal static class PipelineCacheFile
{
	const uint Magic = 0x43505242; // "BRPC"
	const uint Version = 1;
	const int HeaderSize = 20;

	/// <summary>Maximum cache payload size in bytes.</summary>
	public const int MaxBytes = 1 << 30;

	/// <summary>The file for a device: <c>vendor-device-driver-uuid.bin</c> in <paramref name="folder"/>.</summary>
	public static string PathFor( string folder, uint vendor, uint device, uint driver, ReadOnlySpan<byte> uuid ) => Path.Combine( folder, $"{vendor:x4}-{device:x4}-{driver:x8}-{Convert.ToHexStringLower( uuid )}.bin" );

	/// <summary>The cache data saved at <paramref name="path"/>, or null when there's none or it's damaged.</summary>
	public static byte[] Load( string path ) => Load( path, out _ );

	/// <summary>
	/// The cache data saved at <paramref name="path"/>, or null when there's none or it's damaged; for a damaged or unreadable
	/// one, <paramref name="problem"/> says how (<c>checksum mismatch</c>). A missing file, or one an older version wrote,
	/// isn't a problem: the cache is made anew.
	/// </summary>
	public static byte[] Load( string path, out string problem )
	{
		problem = null;
		try
		{
			if ( !File.Exists( path ) ) return null;

			using var stream = File.OpenRead( path );
			Span<byte> header = stackalloc byte[HeaderSize];
			if ( stream.ReadAtLeast( header, HeaderSize, throwOnEndOfStream: false ) != HeaderSize ) return Damaged( "truncated header", out problem );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Magic ) return Damaged( "not a pipeline cache file", out problem );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( header[4..] ) != Version ) return null;

			var length = BinaryPrimitives.ReadUInt32LittleEndian( header[8..] );
			if ( length > MaxBytes || length != stream.Length - HeaderSize ) return Damaged( "size mismatch", out problem );

			var payload = new byte[length];
			if ( stream.ReadAtLeast( payload, payload.Length, throwOnEndOfStream: false ) != payload.Length ) return Damaged( "short read", out problem );
			return Checksum( payload ) == BinaryPrimitives.ReadUInt64LittleEndian( header[12..] ) ? payload : Damaged( "checksum mismatch", out problem );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return Damaged( $"unreadable ({e.GetType().Name})", out problem );
		}
	}

	static byte[] Damaged( string how, out string problem )
	{
		problem = how;
		return null;
	}

	/// <summary>Write <paramref name="data"/> to <paramref name="path"/> through a temporary file; false if it couldn't.</summary>
	public static bool Save( string path, ReadOnlySpan<byte> data )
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

	/// <summary>64-bit FNV-1a, eight bytes at a time.</summary>
	public static ulong Checksum( ReadOnlySpan<byte> data )
	{
		var hash = 0xcbf29ce484222325UL;
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>( data );
		foreach ( var word in words ) hash = (hash ^ word) * 0x100000001b3UL;
		for ( int i = words.Length * 8; i < data.Length; i++ ) hash = (hash ^ data[i]) * 0x100000001b3UL;
		return hash;
	}
}
