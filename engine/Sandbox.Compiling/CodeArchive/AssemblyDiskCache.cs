using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Sandbox;

/// <summary>
/// Disposable local compiler results. Each file holds the checksum followed by the DLL.
/// </summary>
internal sealed class AssemblyDiskCache( string directory, long byteLimit = 256L * 1024 * 1024 )
{
	internal const string LocalDirectory = ".source2/precompile";
	const int HeaderSize = SHA256.HashSizeInBytes;
	const int MaxEntryBytes = 32 * 1024 * 1024;

	internal byte[] Load( string key )
	{
		try
		{
			var file = new FileInfo( Path.Combine( directory, $"{key}.cache" ) );
			if ( !file.Exists || file.Attributes.HasFlag( FileAttributes.ReparsePoint ) ) return null;

			using var stream = file.Open( FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete );
			if ( stream.Length is <= HeaderSize or > MaxEntryBytes + HeaderSize ) return null;

			Span<byte> expected = stackalloc byte[HeaderSize];
			stream.ReadExactly( expected );
			var bytes = new byte[(int)stream.Length - HeaderSize];
			stream.ReadExactly( bytes );
			if ( !expected.SequenceEqual( CodeArchiveCacheKey.Checksum( key, bytes ) ) ) return null;

			try { file.LastWriteTimeUtc = DateTime.UtcNow; }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			return bytes;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	internal void Store( CompilerOutput output )
	{
		var bytes = output.AssemblyData;
		if ( bytes.Length > MaxEntryBytes || bytes.LongLength + HeaderSize > byteLimit ) return;

		try
		{
			Directory.CreateDirectory( directory );
			var temp = Path.Combine( directory, $"{Guid.NewGuid():N}.tmp" );
			try
			{
				using ( var stream = File.Open( temp, FileMode.CreateNew, FileAccess.Write, FileShare.None ) )
				{
					stream.Write( CodeArchiveCacheKey.Checksum( output.CacheKey, bytes ) );
					stream.Write( bytes );
				}

				// Concurrent writers can publish in either order. Readers always get a complete entry.
				File.Move( temp, Path.Combine( directory, $"{output.CacheKey}.cache" ), overwrite: true );
			}
			finally
			{
				File.Delete( temp );
			}

			Trim();
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Couldn't update the local assembly cache: {e.Message}" );
		}
	}

	void Trim()
	{
		var files = new DirectoryInfo( directory ).EnumerateFiles()
			.Where( f => !f.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
			.OrderByDescending( f => f.LastWriteTimeUtc );

		long size = 0;
		int count = 0;
		foreach ( var file in files )
		{
			var name = Path.GetFileNameWithoutExtension( file.Name );
			if ( file.Extension == ".cache" && name.Length == 64 && name.All( char.IsAsciiHexDigit ) )
			{
				size += file.Length;
				if ( size <= byteLimit && ++count <= 256 ) continue;
			}
			else if ( file.Extension == ".tmp" )
			{
				if ( !Guid.TryParseExact( name, "N", out _ ) || file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays( -1 ) ) continue;
			}
			// Remove DLLs and checksums from the previous cache format.
			else if ( !Regex.IsMatch( file.Name, @"\A[a-z0-9_-]{1,64}\.[0-9a-f]{32}\.(dll|sha256)\z" ) )
			{
				continue;
			}

			try { file.Delete(); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}
	}
}
