using System.IO.Compression;
using System.Text;
using System.Xml;
using Svg;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Reads SVG documents so that nothing but what's in them gets drawn. Pictures they link to could be any file or address, which
/// the compile wouldn't know it depends on, so only embedded ones stay.
/// </summary>
static class SvgSource
{
	/// <summary>Elements inside each other are read and drawn by methods that call themselves.</summary>
	const int MaxDepth = 256;

	/// <summary>How many documents can be embedded in each other.</summary>
	const int MaxEmbedded = 4;

	const int MaxSize = 1 << 28;

	/// <summary>A link that nothing is drawn for. Filters can't do without one.</summary>
	const string Nothing = "data:,";

	/// <param name="linked">Whether it had links to pictures, which are gone.</param>
	/// <exception cref="InvalidDataException">It can't be read.</exception>
	public static SvgDocument Read( byte[] data, out bool linked )
	{
		try
		{
			return Read( data, 0, out linked );
		}
		catch ( XmlException e )
		{
			throw new InvalidDataException( e.Message );
		}
	}

	static SvgDocument Read( byte[] data, int depth, out bool linked )
	{
		// Entities can only be the document's own
		var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null };
		using ( var elements = XmlReader.Create( new MemoryStream( data ), options ) )
		{
			while ( elements.Read() )
				if ( elements.Depth > MaxDepth ) throw new InvalidDataException( $"it has elements nested deeper than {MaxDepth}" );
		}

		using var reader = XmlReader.Create( new MemoryStream( data ), options );
		var document = SvgDocument.Open<SvgDocument>( reader ) ?? throw new InvalidDataException( "it isn't an SVG picture" );
		linked = false;

		// Styles can set these too, and have by now
		foreach ( var element in document.Descendants() )
		{
			if ( element is SvgImage { Href: { } link } image ) image.Href = Embedded( link, depth, ref linked );
			else if ( element is Svg.FilterEffects.SvgImage filter ) filter.Href = Embedded( filter.Href ?? Nothing, depth, ref linked );
		}
		return document;
	}

	/// <summary>A link that only leads to what's in it.</summary>
	static string Embedded( string link, int depth, ref bool linked )
	{
		var comma = link.IndexOf( ',' );
		if ( !link.StartsWith( "data:", StringComparison.OrdinalIgnoreCase ) || comma < 0 )
		{
			linked = true;
			return Nothing;
		}

		var header = link.AsSpan( 0, comma );
		var data = link.AsSpan( comma + 1 );
		var isText = !header.TrimEnd().EndsWith( "base64", StringComparison.OrdinalIgnoreCase );
		try
		{
			var bytes = isText ? Encoding.UTF8.GetBytes( data.ToString() ) : Convert.FromBase64String( data.ToString() );
			var isPacked = !isText && bytes is [0x1f, 0x8b, ..];
			if ( !isPacked && !header.Contains( "svg", StringComparison.OrdinalIgnoreCase ) ) return link;

			// A document can link to others from in there
			if ( isPacked ) bytes = Unpack( bytes );
			if ( depth < MaxEmbedded )
			{
				Read( bytes, depth + 1, out var outside );
				if ( !outside ) return $"data:image/svg+xml;base64,{Convert.ToBase64String( bytes )}";
				linked = true;
			}
		}
		catch ( Exception e ) when ( e is FormatException or XmlException or InvalidDataException )
		{
			// What can't be read isn't drawn
		}
		return Nothing;
	}

	static byte[] Unpack( byte[] packed )
	{
		using var stream = new GZipStream( new MemoryStream( packed ), CompressionMode.Decompress );
		using var result = new MemoryStream();
		var buffer = new byte[1 << 16];
		while ( stream.Read( buffer ) is > 0 and var read )
		{
			if ( result.Length + read > MaxSize ) throw new InvalidDataException( "it's too large" );
			result.Write( buffer, 0, read );
		}
		return result.ToArray();
	}
}
