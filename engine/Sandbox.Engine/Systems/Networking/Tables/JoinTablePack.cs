using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Sandbox.Network;

internal sealed record JoinTablePack( byte[][] Entries, byte[] Digests, NetworkAssetManifest LargeFiles )
{
	internal const int MaxEntries = 3072;
	internal const int MinEntryBytes = 256;
	internal const int MaxTotalBytes = 32 * 1024 * 1024;

	internal const int MaxLargeManifestBytes = 1024 * 1024;
	internal const long MaxPrecheckBytes = 512 * 1024 * 1024;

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

			if ( count is < 0 or > MaxEntries )
				return null;

			var entries = new byte[count][];
			var digests = new byte[count * SHA256.HashSizeInBytes];
			var bytesLeft = MaxTotalBytes;

			for ( int i = 0; i < count; i++ )
			{
				var length = reader.ReadInt32();

				if ( length is < MinEntryBytes or > StringTable.MaxEntryBytes || length > bytesLeft )
					return null;

				bytesLeft -= length;

				entries[i] = new byte[length];
				stream.ReadExactly( entries[i] );

				SHA256.HashData( entries[i], digests.AsSpan( i * SHA256.HashSizeInBytes ) );
			}

			var largeFiles = ReadLargeFiles( reader );

			if ( stream.ReadByte() != -1 )
				return null;

			return new JoinTablePack( entries, digests, largeFiles );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			return null;
		}
	}

	static NetworkAssetManifest ReadLargeFiles( BinaryReader reader )
	{
		var length = reader.ReadInt32();

		if ( length == 0 )
			return null;

		if ( length is < 0 or > MaxLargeManifestBytes )
			throw new InvalidDataException( "Invalid cached asset manifest length." );

		var bytes = new byte[length];
		reader.BaseStream.ReadExactly( bytes );

		var manifest = NetworkAssetManifest.Decode( bytes, default );

		if ( manifest.Files.Count > MaxEntries )
			return null;

		var precheckBytesLeft = MaxPrecheckBytes;

		foreach ( var info in manifest.Files.Values )
		{
			if ( info.Size > precheckBytesLeft )
				return null;

			precheckBytesLeft -= info.Size;
		}

		return manifest;
	}

	internal static void Write( string path, List<byte[]> entries, byte[] largeFileManifest )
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

				writer.Write( largeFileManifest?.Length ?? 0 );

				if ( largeFileManifest is not null )
					writer.Write( largeFileManifest );
			}

			File.Move( tempPath, path, overwrite: true );
		}
		finally
		{
			File.Delete( tempPath );
		}
	}
}
