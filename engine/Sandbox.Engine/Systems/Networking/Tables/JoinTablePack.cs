using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Sandbox.Network;

internal sealed record JoinTablePack( byte[][] Entries, byte[] Manifest )
{
	internal const int MaxEntries = 3072;
	const int MinEntryBytes = 256;
	const int MaxTotalBytes = 32 * 1024 * 1024;

	const int WindowLog2 = 20;

	static readonly ZstandardCompressionOptions Compression = new()
	{
		Quality = 1,
		WindowLog2 = WindowLog2,
		AppendChecksum = true
	};

	static readonly ZstandardDecompressionOptions Decompression = new()
	{
		MaxWindowLog2 = WindowLog2
	};

	internal static bool Eligible( int length, int bytesLeft = MaxTotalBytes ) =>
		length is >= MinEntryBytes and <= StringTable.MaxEntryBytes && length <= bytesLeft;

	internal static List<byte[]> CaptureEntries( List<StringTable> tables )
	{
		var captured = new List<byte[]>();
		var bytesLeft = MaxTotalBytes;

		foreach ( var table in tables )
		{
			if ( !table.CachedForRejoin )
				continue;

			foreach ( var entry in table.Entries.Values )
			{
				var data = entry.Data;
				if ( !Eligible( data.Length, bytesLeft ) )
					continue;

				captured.Add( data );
				bytesLeft -= data.Length;

				if ( captured.Count == MaxEntries || bytesLeft < MinEntryBytes )
					return captured;
			}
		}

		return captured;
	}

	internal bool MatchesEntries( List<byte[]> captured )
	{
		if ( captured.Count != Entries.Length )
			return false;

		for ( int i = 0; i < Entries.Length; i++ )
		{
			if ( !Entries[i].AsSpan().SequenceEqual( captured[i] ) )
				return false;
		}

		return true;
	}

	internal static JoinTablePack Read( string path )
	{
		if ( !File.Exists( path ) )
			return null;

		try
		{
			using var file = File.OpenRead( path );
			using var stream = new ZstandardStream( file, Decompression );
			using var reader = new BinaryReader( stream );

			var count = reader.ReadInt32();

			if ( count is <= 0 or > MaxEntries )
				return null;

			var entries = new byte[count][];
			var manifest = new byte[count * sizeof( ulong )];
			var hashes = MemoryMarshal.Cast<byte, ulong>( manifest );
			var bytesLeft = MaxTotalBytes;

			for ( int i = 0; i < count; i++ )
			{
				var length = reader.ReadInt32();

				if ( !Eligible( length, bytesLeft ) )
					return null;

				bytesLeft -= length;

				entries[i] = new byte[length];
				stream.ReadExactly( entries[i] );

				hashes[i] = Hashing.XxHash3.HashToUInt64( entries[i] );
			}

			return stream.ReadByte() == -1 ? new JoinTablePack( entries, manifest ) : null;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			return null;
		}
	}

	internal static void Write( string path, List<byte[]> entries )
	{
		var tempPath = path + "." + Guid.NewGuid().ToString( "N" );

		try
		{
			using ( var file = File.Create( tempPath ) )
			using ( var stream = new ZstandardStream( file, Compression ) )
			using ( var writer = new BinaryWriter( stream ) )
			{
				writer.Write( entries.Count );

				foreach ( var entry in entries )
				{
					writer.Write( entry.Length );
					writer.Write( entry );
				}
			}

			File.Move( tempPath, path, overwrite: true );
		}
		finally
		{
			File.Delete( tempPath );
		}
	}
}
