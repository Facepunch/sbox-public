namespace Borealis.Backend;

/// <summary>Reads cache files into scratch arrays. Call <see cref="Return"/> after copying the data to keep.</summary>
internal static class PooledFile
{
	/// <summary>Read the file into a rented array. Only its first <paramref name="length"/> bytes contain file data.</summary>
	public static byte[] Read( string path, out int length, ScratchPools scratch )
	{
		// Positioned reads avoid allocating a FileStream.
		using var file = System.IO.File.OpenHandle( path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, System.IO.FileOptions.SequentialScan );
		length = checked((int)System.IO.RandomAccess.GetLength( file ));
		var buffer = scratch.Rent<byte>( length );
		try
		{
			for ( int read = 0; read < length; )
			{
				var got = System.IO.RandomAccess.Read( file, buffer.AsSpan( read, length - read ), read );
				if ( got <= 0 ) throw new System.IO.EndOfStreamException( $"{path} ended while it was read" );
				read += got;
			}

			return buffer;
		}
		catch
		{
			scratch.Return( buffer );
			throw;
		}
	}

	/// <summary>Build the sharded path <c>folder/ke/key.bin</c> in one allocation.</summary>
	public static string CachePath( string folder, string key ) => string.Create( folder.Length + key.Length + 8, (folder, key), static ( span, state ) =>
	{
		var (folder, key) = state;
		folder.CopyTo( span );
		var at = folder.Length;
		span[at++] = System.IO.Path.DirectorySeparatorChar;
		key.AsSpan( 0, 2 ).CopyTo( span[at..] );
		at += 2;
		span[at++] = System.IO.Path.DirectorySeparatorChar;
		key.CopyTo( span[at..] );
		at += key.Length;
		".bin".CopyTo( span[at..] );
	} );

	/// <summary>Give back an array <see cref="Read"/> returned, to the pools it came from.</summary>
	public static void Return( byte[] buffer, ScratchPools scratch ) => scratch.Return( buffer );
}
