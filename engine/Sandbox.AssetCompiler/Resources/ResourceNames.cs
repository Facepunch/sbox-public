using System.Buffers.Binary;
using System.Text;

namespace Sandbox.AssetCompiler.Resources;

/// <summary>How compiled files name other resources, and the ids they're found by.</summary>
public static class ResourceNames
{
	static readonly HashSet<string> extensions = new( StringComparer.OrdinalIgnoreCase )
	{
		"ag", "anim", "shader", "skel", "vagrp", "vanim", "vanmgrph", "vcompmat", "vdata", "vents", "vfx", "vmap", "vmat", "vmdl",
		"vmesh", "vmorf", "vpcf", "vphys", "vphzc", "vpk", "vpost", "vrman", "vseq", "vsky", "vsnap", "vsnd", "vsndevts",
		"vsubgrph", "vsurf", "vtex", "vvis", "vwnod", "vwrld",
	};

	/// <summary>
	/// Lowercase with forward slashes, relative to its mod. With an <paramref name="extension"/> (without its dot) a name
	/// that has none gets it, one of another resource type is an error, and any other dot is part of the name. The name of a
	/// compiled file is its resource's.
	/// </summary>
	public static string Fix( string name, string extension = null )
	{
		if ( string.IsNullOrEmpty( name ) ) return "";
		if ( Path.IsPathRooted( name ) ) throw new ArgumentException( $"\"{name}\" is a full path, not a resource name", nameof( name ) );

		var actual = Path.GetExtension( name ).TrimStart( '.' );
		if ( actual.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) && (extension is null || extensions.Contains( actual[..^2] )) )
		{
			name = name[..^2];
			actual = actual[..^2];
		}
		if ( extension is not null && !actual.Equals( extension, StringComparison.OrdinalIgnoreCase ) )
		{
			if ( extensions.Contains( actual ) ) throw new ArgumentException( $"\"{name}\" isn't a .{extension}", nameof( name ) );
			name = $"{name}.{extension}";
		}

		var parts = new List<string>();
		foreach ( var part in name.ToLowerInvariant().Split( ['/', '\\'], StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( part == "." ) continue;
			if ( part == ".." && parts.Count > 0 && parts[^1] != ".." ) parts.RemoveAt( parts.Count - 1 );
			else parts.Add( part );
		}
		return string.Join( '/', parts );
	}

	/// <summary>The id of a name <see cref="Fix"/> made.</summary>
	public static ulong Id( string name ) => name.Length == 0 ? 0 : Murmur64( Encoding.UTF8.GetBytes( name ), 0xEDABCDEF );

	/// <summary>MurmurHash64B, as tier0 has it.</summary>
	public static ulong Murmur64( ReadOnlySpan<byte> key, uint seed )
	{
		const uint m = 0x5bd1e995;
		static uint Mix( uint k )
		{
			k *= m;
			k ^= k >> 24;
			return k * m;
		}

		var h1 = seed ^ (uint)key.Length;
		var h2 = 0u;
		while ( key.Length >= 8 )
		{
			h1 = h1 * m ^ Mix( BinaryPrimitives.ReadUInt32LittleEndian( key ) );
			h2 = h2 * m ^ Mix( BinaryPrimitives.ReadUInt32LittleEndian( key[4..] ) );
			key = key[8..];
		}

		if ( key.Length >= 4 )
		{
			h1 = h1 * m ^ Mix( BinaryPrimitives.ReadUInt32LittleEndian( key ) );
			key = key[4..];
		}

		if ( key.Length > 0 )
		{
			if ( key.Length > 2 ) h2 ^= (uint)key[2] << 16;
			if ( key.Length > 1 ) h2 ^= (uint)key[1] << 8;
			h2 = (h2 ^ key[0]) * m;
		}

		h1 = (h1 ^ h2 >> 18) * m;
		h2 = (h2 ^ h1 >> 22) * m;
		h1 = (h1 ^ h2 >> 17) * m;
		h2 = (h2 ^ h1 >> 19) * m;
		return (ulong)h1 << 32 | h2;
	}
}
