using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// What game an exported Linux executable is. ELF files have no resources, so the executable ends with this as JSON, its
/// byte length and a marker, which the loader ignores.
/// </summary>
internal sealed record StandaloneData( StandaloneManifest Manifest, string ProjectConfig )
{
	static ReadOnlySpan<byte> Marker => "SBOXGAME"u8;

	internal void AppendTo( string executable )
	{
		var json = JsonSerializer.SerializeToUtf8Bytes( this );
		Span<byte> length = stackalloc byte[4];
		BinaryPrimitives.WriteInt32LittleEndian( length, json.Length );

		using var file = new FileStream( executable, FileMode.Append );
		file.Write( json );
		file.Write( length );
		file.Write( Marker );
	}

	internal static StandaloneData Read( string executable )
	{
		using var file = File.OpenRead( executable );
		var footer = new byte[4 + Marker.Length];
		if ( file.Length > footer.Length )
		{
			file.Seek( -footer.Length, SeekOrigin.End );
			file.ReadExactly( footer );
		}

		var length = BinaryPrimitives.ReadInt32LittleEndian( footer );
		if ( !footer.AsSpan( 4 ).SequenceEqual( Marker ) || length <= 0 || length > file.Length - footer.Length )
			throw new InvalidDataException( $"'{executable}' has no game in it - it wasn't produced by the standalone exporter" );

		var json = new byte[length];
		file.Seek( -footer.Length - length, SeekOrigin.End );
		file.ReadExactly( json );
		return JsonSerializer.Deserialize<StandaloneData>( json );
	}
}
