using Sandbox.ContentBuild;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Facepunch.Steps;

/// <summary>Generated runtime files for a full build. Tracked assets travel with the checkout.</summary>
internal static class ContentManifest
{
	static string Manifest( string game ) => Path.Combine( game, ".source2", "content-manifest.json" );

	internal static void Invalidate( string game )
	{
		if ( File.Exists( Manifest( game ) ) ) File.Delete( Manifest( game ) );
	}

	static void Validate( string relative )
	{
		if ( Path.IsPathRooted( relative ) || relative.Contains( ':' ) ||
			Array.Exists( relative.Split( '/', '\\' ), part => part is ".." or "." or "" or ".sbox" or ".source2" ) ||
			!ContentRoots.IsRuntimeFile( relative ) )
			throw new InvalidDataException( $"Unexpected runtime path: {relative}" );
	}

	internal static void Write( string game, IReadOnlyDictionary<string, string> outputs )
	{
		var files = new Dictionary<string, string>();
		foreach ( var (file, hash) in outputs )
		{
			if ( !ContentRoots.IsRuntimeFile( file ) ) continue;
			var relative = Path.GetRelativePath( game, file ).Replace( '\\', '/' );
			Validate( relative );
			files.Add( relative, hash );
		}
		var path = Manifest( game );
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		File.WriteAllText( path, JsonSerializer.Serialize( files ) );
	}

	internal static Dictionary<string, string> Read( string game )
	{
		var files = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (relative, hash) in JsonSerializer.Deserialize<Dictionary<string, string>>( File.ReadAllText( Manifest( game ) ) ) )
		{
			Validate( relative );
			if ( string.IsNullOrEmpty( hash ) ) throw new InvalidDataException( $"Missing content hash: {relative}" );
			files.Add( Path.GetFullPath( relative, game ), hash );
		}
		return files;
	}

	/// <summary>Check the bytes going to the share or ZIP against the original build record.</summary>
	internal static long Copy( string source, Stream output, string expected, Crc32 crc = null )
	{
		using var input = new FileStream( source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan );
		var hash = expected is null ? null : new XxHash3();
		var buffer = ArrayPool<byte>.Shared.Rent( 1024 * 1024 );
		try
		{
			int read;
			while ( (read = input.Read( buffer, 0, buffer.Length )) > 0 )
			{
				hash?.Append( buffer.AsSpan( 0, read ) );
				crc?.Append( buffer.AsSpan( 0, read ) );
				output.Write( buffer, 0, read );
			}
			if ( hash is not null && $"{hash.GetCurrentHashAsUInt64():x16}" != expected )
				throw new InvalidDataException( $"Content changed after build: {source}" );
			return input.Position;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	/// <summary>Publish only a complete upload, replacing any previous attempt for this run.</summary>
	internal static void Upload( string game, string runFolder )
	{
		var files = Read( game );
		var destination = Path.Combine( runFolder, "content" );
		var incoming = Directory.CreateDirectory( destination + ".upload-" + Guid.NewGuid().ToString( "N" ) ).FullName;
		try
		{
			Parallel.ForEach( files, new ParallelOptions { MaxDegreeOfParallelism = 16 }, file =>
			{
				var target = Path.Combine( incoming, Path.GetRelativePath( game, file.Key ) );
				for ( var attempt = 0; ; attempt++ )
				{
					try
					{
						Directory.CreateDirectory( Path.GetDirectoryName( target ) );
						using var output = File.Create( target );
						Copy( file.Key, output, file.Value );
						break;
					}
					catch ( IOException ) when ( attempt < 3 ) { Thread.Sleep( TimeSpan.FromSeconds( 5 ) ); }
				}
			} );

			if ( Directory.Exists( destination ) ) Directory.Delete( destination, true );
			Directory.Move( incoming, destination );
		}
		finally
		{
			if ( Directory.Exists( incoming ) ) Directory.Delete( incoming, true );
		}
	}
}
