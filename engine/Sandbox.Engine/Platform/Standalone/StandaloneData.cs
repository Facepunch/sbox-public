using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// The manifest and project config of a game exported for a platform whose executables have no resources: appended to the
/// executable, which its loader ignores. Laid out as the data, its length, then a marker, so it's found from the end.
/// </summary>
internal static class StandaloneData
{
	private static ReadOnlySpan<byte> Marker => "SBOXGAME"u8;

	public static void Append( string path, IReadOnlyDictionary<string, string> data )
	{
		var payload = JsonSerializer.SerializeToUtf8Bytes( data );
		Span<byte> length = stackalloc byte[4];
		BinaryPrimitives.WriteInt32LittleEndian( length, payload.Length );

		using var file = new FileStream( path, FileMode.Append, FileAccess.Write );
		file.Write( payload );
		file.Write( length );
		file.Write( Marker );
	}

	/// <summary>
	/// What <see cref="Append"/> added to the file, or null if nothing was.
	/// </summary>
	public static Dictionary<string, string> Read( string path )
	{
		using var file = File.OpenRead( path );
		var footer = new byte[4 + Marker.Length];
		if ( file.Length < footer.Length ) return null;

		file.Seek( -footer.Length, SeekOrigin.End );
		file.ReadExactly( footer );
		if ( !footer.AsSpan( 4 ).SequenceEqual( Marker ) ) return null;

		var length = BinaryPrimitives.ReadInt32LittleEndian( footer );
		if ( length <= 0 || length > file.Length - footer.Length ) return null;

		var payload = new byte[length];
		file.Seek( -footer.Length - length, SeekOrigin.End );
		file.ReadExactly( payload );
		return JsonSerializer.Deserialize<Dictionary<string, string>>( Encoding.UTF8.GetString( payload ) );
	}
}
