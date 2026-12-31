using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Reads portable float maps, which are plain floats after a line of text or three. Rows are kept in the order they're
/// stored, though the format says the bottom one is first: the tools that write them for textures don't agree with it.
/// </summary>
static class PfmReader
{
	public static FloatImage Read( byte[] data )
	{
		var at = 0;
		var kind = Word( data, ref at );
		if ( kind is not ("PF" or "Pf") ) throw new InvalidDataException( "it isn't a float map" );
		if ( !int.TryParse( Word( data, ref at ), CultureInfo.InvariantCulture, out var width ) ||
			!int.TryParse( Word( data, ref at ), CultureInfo.InvariantCulture, out var height ) ||
			!float.TryParse( Word( data, ref at ), CultureInfo.InvariantCulture, out var scale ) ) throw new InvalidDataException( "its header can't be read" );

		var channels = kind == "PF" ? 3 : 1;
		var texels = ImageFile.CheckSize( width, height );
		if ( data.Length - at < (long)texels * channels * 4 ) throw new InvalidDataException( "it's cut short" );

		var image = new FloatImage( width, height, 1, channels == 3 ? Channels.Color : Channels.Red );
		for ( var i = 0; i < texels * channels; i++ )
		{
			var from = data.AsSpan( at + i * 4 );
			image[i % channels][i / channels] = scale < 0 ? BinaryPrimitives.ReadSingleLittleEndian( from ) : BinaryPrimitives.ReadSingleBigEndian( from );
		}
		return image;
	}

	/// <summary>The next word, and the one character after it.</summary>
	static string Word( byte[] data, ref int at )
	{
		while ( at < data.Length && data[at] <= ' ' ) at++;
		var start = at;
		while ( at < data.Length && data[at] > ' ' && at - start < 64 ) at++;
		var word = Encoding.ASCII.GetString( data, start, at - start );
		at = Math.Min( at + 1, data.Length );
		return word;
	}
}
