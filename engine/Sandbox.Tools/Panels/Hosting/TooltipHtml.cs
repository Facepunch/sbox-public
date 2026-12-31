using System;
using System.Text.RegularExpressions;

namespace Editor;

/// <summary>
/// Gets a tooltip's HTML ready for a rich label, which draws all the space there is in it, and only knows
/// about line breaks and inline tags.
/// </summary>
internal static partial class TooltipHtml
{
	public const string Styles = "b { font-weight: 700; } em { font-style: italic; }";

	/// <summary>
	/// Whether text has a tag in it, rather than just something that's less than something else.
	/// </summary>
	public static bool IsHtml( string text )
	{
		for ( var i = text.IndexOf( '<' ); i >= 0 && i + 1 < text.Length; i = text.IndexOf( '<', i + 1 ) )
		{
			if ( (char.IsAsciiLetter( text[i + 1] ) || text[i + 1] == '/') && text.IndexOf( '>', i ) > 0 ) return true;
		}

		return false;
	}

	/// <summary>
	/// Make runs of space into one space, headings bold, and put line breaks between blocks. A rule is an empty line.
	/// Italics are <c>em</c>, as <c>i</c> is for icons in our stylesheets.
	/// </summary>
	public static string Flatten( string html )
	{
		html = Space().Replace( html, " " );
		html = HeadingStart().Replace( html, "<p><b>" );
		html = HeadingEnd().Replace( html, "</b></p>" );
		html = Italic().Replace( html, "$1em" );
		html = Blocks().Replace( html, x => x.Value.Contains( "<hr", StringComparison.OrdinalIgnoreCase ) ? "<br><br>" : "<br>" );
		html = Break().Replace( html, "<br>" );
		return Ends().Replace( html, "" );
	}

	[GeneratedRegex( @"[ \t\r\n\f]+" )]
	private static partial Regex Space();

	[GeneratedRegex( @"<h[1-6]\b[^>]*>", RegexOptions.IgnoreCase )]
	private static partial Regex HeadingStart();

	[GeneratedRegex( @"</h[1-6] ?>", RegexOptions.IgnoreCase )]
	private static partial Regex HeadingEnd();

	[GeneratedRegex( @"(</?)i\b", RegexOptions.IgnoreCase )]
	private static partial Regex Italic();

	[GeneratedRegex( @"(?: ?<(?:/?(?:p|div)|hr)\b[^>]*>)+", RegexOptions.IgnoreCase )]
	private static partial Regex Blocks();

	[GeneratedRegex( @" ?<br ?/?> ?", RegexOptions.IgnoreCase )]
	private static partial Regex Break();

	[GeneratedRegex( @"^(?:<br>| )+|(?:<br>| )+$" )]
	private static partial Regex Ends();
}
