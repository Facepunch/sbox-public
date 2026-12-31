using System;

namespace Editor;

/// <summary>
/// How a run of text looks, where that isn't like the rest of what it's in. Anything null is.
/// </summary>
internal readonly record struct TextFormat
{
	public Color? Color { get; init; }
	public Color? Background { get; init; }
	public string FontFamily { get; init; }

	/// <summary>Height in units.</summary>
	public int? FontSize { get; init; }

	/// <summary>As <see cref="Paint.SetFont(string, float, int, bool, bool)"/> takes it.</summary>
	public int? FontWeight { get; init; }

	public bool Italic { get; init; }
	public bool Underline { get; init; }
	public bool LineThrough { get; init; }

	/// <summary>Where it goes when it's clicked.</summary>
	public string Link { get; init; }
}

/// <summary>
/// The font a widget's text is in, as its stylesheets say.
/// </summary>
/// <param name="Family">Null is the editor's font.</param>
/// <param name="Pixels">Height in units.</param>
/// <param name="Weight">As <see cref="Paint.SetFont(string, float, int, bool, bool)"/> takes it.</param>
/// <param name="Italic">Use the italic face.</param>
internal readonly record struct TextFont( string Family, int Pixels, int Weight, bool Italic = false )
{
	/// <summary>
	/// Text no stylesheet mentions: 8 points.
	/// </summary>
	public static TextFont Default => new( null, 11, 400 );

	public static TextFont Of( WidgetStyle style ) => new(
		style.FontFamily,
		style.FontSize is { } size ? Math.Max( (int)MathF.Round( size ), 1 ) : Default.Pixels,
		style.FontWeight is { } weight ? FromCssWeight( weight ) : Default.Weight );

	/// <summary>
	/// Stylesheet weights came out lighter in Qt than the ones given to Paint: 400 really is regular there.
	/// </summary>
	public static int FromCssWeight( int weight ) => weight switch
	{
		< 350 => 200,
		< 408 => 300,
		< 488 => 400,
		< 600 => 500,
		<= 700 => 600,
		<= 800 => 650,
		_ => 700
	};

	/// <summary>How high a line is.</summary>
	public int LineHeight => Paint.MeasureFont( this );

	/// <summary>How wide some text is on one line.</summary>
	public int WidthOf( string text ) => (int)Paint.MeasureText( text, this ).x;

	public TextFont With( in TextFormat format ) => new(
		format.FontFamily ?? Family,
		format.FontSize ?? Pixels,
		format.FontWeight ?? Weight,
		format.Italic || Italic );
}
