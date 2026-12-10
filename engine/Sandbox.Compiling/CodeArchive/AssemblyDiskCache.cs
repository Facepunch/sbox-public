using System.IO;
using System.Security.Cryptography;

namespace Sandbox;

/// <summary>
/// Reads shipped DLLs first. Only the engine's local cache changes when a player compiles.
/// </summary>
internal sealed class AssemblyDiskCache( string shipped, string local, long byteLimit = 256L * 1024 * 1024 )
{
	const int MaxEntryBytes = 32 * 1024 * 1024;

	internal byte[] LoadShipped( CompilerOutput output ) => Read( shipped, output, writable: false );
	internal byte[] LoadLocal( CompilerOutput output ) => Read( local, output, writable: true );

	byte[] Read( string directory, CompilerOutput output, bool writable )
	{
		if ( directory is null ) return null;

		var key = output.CacheKey;
		try
		{
			var file = new FileInfo( Path.Combine( directory, $"{key}.dll" ) );
			var checksum = new FileInfo( Path.Combine( directory, $"{key}.sha256" ) );
			if ( !file.Exists || !checksum.Exists || file.Attributes.HasFlag( FileAttributes.ReparsePoint ) || checksum.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
				return null;

			using var stream = new FileStream( file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete );
			using var metadata = new FileStream( checksum.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete );
			if ( stream.Length > MaxEntryBytes || metadata.Length != SHA256.HashSizeInBytes ) return null;

			var bytes = new byte[(int)stream.Length];
			stream.ReadExactly( bytes );
			Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
			metadata.ReadExactly( expected );
			if ( !expected.SequenceEqual( Checksum( key, bytes ) ) ) return null;

			if ( writable ) Touch( file );
			return bytes;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// Another process can delete or lock an entry between the checks and the reads.
		}

		return null;
	}

	internal void Store( CompilerOutput output )
	{
		if ( local is null || output.AssemblyData.LongLength > Math.Min( byteLimit, MaxEntryBytes ) )
			return;

		try
		{
			Directory.CreateDirectory( local );
			// Two compilers may finish the same input at once and stamp different DLL versions.
			// Let one writer publish the DLL and its checksum. Readers verify that the two match.
			using var writer = new FileStream( Path.Combine( local, $"{output.CacheKey}.lock" ), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose );
			Write( local, output.CacheKey, output.AssemblyData );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Couldn't store {output.Compiler.AssemblyName} in the local assembly cache: {e.Message}" );
			return;
		}

		try
		{
			Trim();
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Couldn't trim the local assembly cache: {e.Message}" );
		}
	}

	// The checksum binds the input key to the whole DLL. A truncated DLL or a pair of
	// swapped entries misses. The cache directories must be outside addon-writable filesystems.
	static byte[] Checksum( string key, byte[] bytes )
	{
		using var digest = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		digest.AppendData( Encoding.ASCII.GetBytes( key ) );
		digest.AppendData( bytes );
		return digest.GetHashAndReset();
	}

	internal static string Write( string directory, string key, byte[] bytes )
	{
		if ( bytes.Length > MaxEntryBytes )
			throw new InvalidOperationException( "Assembly exceeds the maximum cache entry size" );

		var name = $"{key}.dll";
		if ( !AssemblyCacheLayout.EntryName.IsMatch( name ) )
			throw new InvalidOperationException( "Invalid assembly cache key" );

		Directory.CreateDirectory( directory );
		// Publish complete files. A reader between the two renames can only get a miss.
		WriteFile( directory, $"{key}.sha256", Checksum( key, bytes ) );
		WriteFile( directory, name, bytes );
		return name;
	}

	static void WriteFile( string directory, string name, byte[] bytes )
	{
		var temporary = Path.Combine( directory, $"{Guid.NewGuid():N}.tmp" );
		try
		{
			File.WriteAllBytes( temporary, bytes );
			File.Move( temporary, Path.Combine( directory, name ), true );
		}
		finally
		{
			File.Delete( temporary );
		}
	}

	static void Touch( FileInfo file )
	{
		try
		{
			file.LastWriteTimeUtc = DateTime.UtcNow;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// A hit is still usable when another process is cleaning up.
		}
	}

	static void TryDelete( FileInfo file )
	{
		try
		{
			file.Delete();
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// Keep cleaning the other entries if this one is locked.
		}
	}

	void Trim()
	{
		var directory = new DirectoryInfo( local );
		foreach ( var temp in directory.EnumerateFiles( "*.tmp" ) )
		{
			if ( Guid.TryParseExact( Path.GetFileNameWithoutExtension( temp.Name ), "N", out _ ) && temp.LastWriteTimeUtc < DateTime.UtcNow.AddDays( -1 ) )
				TryDelete( temp );
		}

		// A crash between publishing the checksum and DLL can leave just the checksum.
		foreach ( var checksum in directory.EnumerateFiles( "*.sha256" ) )
		{
			var dll = Path.ChangeExtension( checksum.FullName, ".dll" );
			if ( AssemblyCacheLayout.EntryName.IsMatch( Path.GetFileName( dll ) ) && checksum.LastWriteTimeUtc < DateTime.UtcNow.AddDays( -1 ) && !File.Exists( dll ) )
				TryDelete( checksum );
		}

		var files = directory.EnumerateFiles( "*.dll" )
			.Where( f => AssemblyCacheLayout.EntryName.IsMatch( f.Name ) && !f.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
			.OrderByDescending( f => f.LastWriteTimeUtc );

		long size = 0;
		int count = 0;
		foreach ( var file in files )
		{
			size += file.Length + SHA256.HashSizeInBytes;
			if ( size > byteLimit || ++count > 256 )
			{
				TryDelete( file );
				TryDelete( new FileInfo( Path.ChangeExtension( file.FullName, ".sha256" ) ) );
			}
		}
	}
}
