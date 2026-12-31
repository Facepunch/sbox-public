using System.Text;

namespace Sandbox.AssetCompiler;

/// <summary>Reads KV3 files, which can be stored as text or as binary.</summary>
static class Kv3Source
{
	/// <summary>The data in a file.</summary>
	/// <exception cref="Kv3ParseException">It's text that isn't right.</exception>
	/// <exception cref="InvalidDataException">It's binary that's damaged.</exception>
	public static Kv3Value Read( byte[] file ) => (Kv3BinaryReader.IsBinary( file ) ? Kv3BinaryReader.Read( file ) : Kv3TextSerializer.Parse( Encoding.UTF8.GetString( file ) )).Root;
}
