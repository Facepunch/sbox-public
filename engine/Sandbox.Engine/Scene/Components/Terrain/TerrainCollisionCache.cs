using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Sandbox.Resources;

namespace Sandbox;

/// <summary>
/// Cooked terrain heightfields kept on this machine, so a terrain whose collision wasn't baked builds it once rather than on
/// every load. Building a 2048² heightfield takes about 3 seconds on the main thread; the cooked copy loads in about 15 ms.
/// The first load builds it as before and writes the cooked copy from a job (serializing takes about as long as building);
/// each load after, host or client, reads it by the hash of the heights and materials it was built from.
/// </summary>
internal static class TerrainCollisionCache
{
	/// <summary>Turns the cache off, to measure or to rule it out.</summary>
	[ConVar( "terrain_collision_cache", ConVarFlags.Protected, Help = "Keep cooked terrain collision on disk so it isn't built again on every load" )]
	internal static bool Enabled { get; set; } = true;

	/// <summary>Bumped when what goes into a cooked heightfield or its key changes.</summary>
	const int Version = 1;

	/// <summary>The cache keeps to about this many bytes, dropping the least recently used.</summary>
	internal static long MaxBytes { get; set; } = 1L << 30;

	/// <summary>The folder mounted for the resource system, and the folder under it that holds the files.</summary>
	const string Root = "/.source2/cache/cooked";
	const string Folder = "terrain_collision";

	static bool mounted;
	static readonly Lock writing = new();

	/// <summary>Whether terrains use the cache here: not in the editor, where they change all the time and bake their own.</summary>
	internal static bool Applies => Enabled && !Application.IsEditor && EngineFileSystem.Root is not null;

	static string FolderPath => EngineFileSystem.Root.GetFullPath( $"{Root}/{Folder}" );

	/// <summary>
	/// The key for a heightfield built from these heights and materials at this size: what the cooked copy holds. The surfaces
	/// and scales are given again when it's added, so they aren't part of it.
	/// </summary>
	internal static string Key( ReadOnlySpan<ushort> heights, ReadOnlySpan<byte> materials, int resolution, int materialCount )
	{
		// Two 64-bit hashes with different seeds: a wrong match would load another terrain's collision
		Span<int> header = [Version, resolution, materialCount, heights.Length, materials.Length];
		Span<ulong> key = stackalloc ulong[2];
		for ( int i = 0; i < key.Length; i++ )
		{
			var hash = new Sandbox.Hashing.XxHash3( 0x7e11a1 + i );
			hash.Append( MemoryMarshal.AsBytes( header ) );
			hash.Append( MemoryMarshal.AsBytes( heights ) );
			hash.Append( materials );
			key[i] = hash.GetCurrentHashAsUInt64();
		}

		return Convert.ToHexString( MemoryMarshal.AsBytes( key ) ).ToLowerInvariant();
	}

	/// <summary>The cooked heightfield for <paramref name="key"/>, or null when there's none (or it can't be read).</summary>
	internal static PhysicsGroupDescription TryLoad( string key )
	{
		if ( !Applies ) return null;

		var file = Path.Combine( FolderPath, $"{key}.vphys_c" );
		if ( !File.Exists( file ) ) return null;

		Mount();
		try
		{
			var physics = PhysicsGroupDescription.Load( $"{Folder}/{key}.vphys" );
			if ( physics is null || !physics.IsValid ) return null;

			// Least recently used goes first when the cache is trimmed
			try { File.SetLastWriteTimeUtc( file, DateTime.UtcNow ); } catch ( IOException ) { } catch ( UnauthorizedAccessException ) { }
			return physics;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't read cooked terrain collision {key}: {e.Message}" );
			return null;
		}
	}

	/// <summary>
	/// Writes <paramref name="shape"/>'s cooked copy as <paramref name="key"/> on a job. The shape must stay as it is until the
	/// returned task has finished: wait for it before changing or removing the shape.
	/// </summary>
	internal static Task Store( string key, PhysicsShape3d shape )
	{
		if ( !Applies || shape is null || !shape.IsValid ) return Task.CompletedTask;

		var folder = FolderPath;
		return Task.Run( () =>
		{
			try
			{
				var data = VPhysWriter.WriteHeightField( shape );
				lock ( writing )
				{
					Directory.CreateDirectory( folder );
					var file = Path.Combine( folder, $"{key}.vphys_c" );
					var temporary = file + ".tmp";
					File.WriteAllBytes( temporary, data );
					File.Move( temporary, file, true );
					Trim( folder );
				}
			}
			catch ( Exception e )
			{
				Log.Warning( $"Couldn't write cooked terrain collision {key}: {e.Message}" );
			}
		} );
	}

	/// <summary>Adds the cache's folder to the resource system's search paths, once.</summary>
	static void Mount()
	{
		if ( mounted ) return;
		mounted = true;

		var root = EngineFileSystem.Root.GetFullPath( Root );
		Directory.CreateDirectory( Path.Combine( root, Folder ) );
		NativeEngine.EngineGlue.AddSearchPath( root, "GAME", false );
	}

	static void Trim( string folder )
	{
		var files = new DirectoryInfo( folder ).GetFiles( "*.vphys_c" );
		var total = files.Sum( f => f.Length );
		if ( total <= MaxBytes ) return;

		foreach ( var file in files.OrderBy( f => f.LastWriteTimeUtc ) )
		{
			if ( total <= MaxBytes ) break;
			total -= file.Length;
			try { file.Delete(); } catch ( IOException ) { } catch ( UnauthorizedAccessException ) { }
		}
	}
}
