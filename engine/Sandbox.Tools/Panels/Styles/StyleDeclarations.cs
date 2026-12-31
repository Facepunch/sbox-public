using System;
using System.Globalization;

namespace Editor;

/// <summary>
/// The declarations of a rule, parsed to what they do to a <see cref="WidgetStyle"/>.
/// </summary>
internal sealed class StyleDeclarations
{
	static readonly HashSet<string> _reported = new();

	readonly List<Action<WidgetStyle>> _apply = new();
	List<string> _unsupported;

	public bool IsEmpty => _apply.Count == 0 && _unsupported is null;

	public static StyleDeclarations Parse( string body )
	{
		var declarations = new StyleDeclarations();

		foreach ( var text in SplitOutsideBrackets( body, ';' ) )
		{
			var colon = text.IndexOf( ':' );
			if ( colon < 0 ) continue;

			var property = text[..colon].Trim().ToLowerInvariant();
			var value = text[(colon + 1)..].Trim();
			if ( property.Length == 0 ) continue;

			if ( declarations.Parse( property, value ) is { } apply ) declarations._apply.Add( apply );
			else (declarations._unsupported ??= new()).Add( $"{property}: {value}" );
		}

		return declarations;
	}

	public void Apply( WidgetStyle style )
	{
		foreach ( var apply in _apply ) apply( style );

		if ( _unsupported is not { } unsupported ) return;
		_unsupported = null;

		// Only what a widget asked for: sheets have plenty for types that don't exist any more
		foreach ( var text in unsupported )
		{
			if ( _reported.Add( text.Split( ':' )[0] ) ) Log.Warning( $"Widget stylesheets don't support \"{text}\"" );
		}
	}

	/// <summary>
	/// What a declaration does, or null if it isn't supported.
	/// </summary>
	Action<WidgetStyle> Parse( string property, string value )
	{
		switch ( property )
		{
			case "background":
			case "background-color":
				if ( value == "none" ) return x => x.BackgroundColor = null;
				return OfColor( value, ( x, c ) => x.BackgroundColor = c );

			case "color": return OfColor( value, ( x, c ) => x.Color = c );
			case "selection-background-color": return OfColor( value, ( x, c ) => x.SelectionBackgroundColor = c );
			case "selection-color": return OfColor( value, ( x, c ) => x.SelectionColor = c );

			case "border": return Border( value, -1 );
			case "border-left": return Border( value, 0 );
			case "border-top": return Border( value, 1 );
			case "border-right": return Border( value, 2 );
			case "border-bottom": return Border( value, 3 );

			case "border-width": return OfEdges( value, ( WidgetStyle x, in BoxEdges<float> e ) => x.BorderWidth = e );
			case "border-left-width": return OfLength( value, ( x, v ) => x.BorderWidth.Left = v );
			case "border-top-width": return OfLength( value, ( x, v ) => x.BorderWidth.Top = v );
			case "border-right-width": return OfLength( value, ( x, v ) => x.BorderWidth.Right = v );
			case "border-bottom-width": return OfLength( value, ( x, v ) => x.BorderWidth.Bottom = v );
			case "border-color": return OfColor( value, ( x, c ) => x.BorderColor = new BoxEdges<Color>( c ) );

			case "border-radius": return OfLength( value, ( x, v ) => x.BorderRadius = new BoxEdges<float>( v ) );
			case "border-top-left-radius": return OfLength( value, ( x, v ) => x.BorderRadius.Left = v );
			case "border-top-right-radius": return OfLength( value, ( x, v ) => x.BorderRadius.Top = v );
			case "border-bottom-right-radius": return OfLength( value, ( x, v ) => x.BorderRadius.Right = v );
			case "border-bottom-left-radius": return OfLength( value, ( x, v ) => x.BorderRadius.Bottom = v );

			case "padding": return OfEdges( value, ( WidgetStyle x, in BoxEdges<float> e ) => { x.Padding = e; x.HasPadding = true; } );
			case "padding-left": return OfLength( value, ( x, v ) => { x.Padding.Left = v; x.HasPadding = true; } );
			case "padding-top": return OfLength( value, ( x, v ) => { x.Padding.Top = v; x.HasPadding = true; } );
			case "padding-right": return OfLength( value, ( x, v ) => { x.Padding.Right = v; x.HasPadding = true; } );
			case "padding-bottom": return OfLength( value, ( x, v ) => { x.Padding.Bottom = v; x.HasPadding = true; } );

			case "margin": return OfEdges( value, ( WidgetStyle x, in BoxEdges<float> e ) => { x.Margin = e; x.HasMargin = true; } );
			case "margin-left": return OfLength( value, ( x, v ) => { x.Margin.Left = v; x.HasMargin = true; } );
			case "margin-top": return OfLength( value, ( x, v ) => { x.Margin.Top = v; x.HasMargin = true; } );
			case "margin-right": return OfLength( value, ( x, v ) => { x.Margin.Right = v; x.HasMargin = true; } );
			case "margin-bottom": return OfLength( value, ( x, v ) => { x.Margin.Bottom = v; x.HasMargin = true; } );

			case "width": return OfLength( value, ( x, v ) => x.Width = v );
			case "height": return OfLength( value, ( x, v ) => x.Height = v );
			case "min-width": return OfLength( value, ( x, v ) => x.MinWidth = v );
			case "min-height": return OfLength( value, ( x, v ) => x.MinHeight = v );
			case "max-width": return OfLength( value, ( x, v ) => x.MaxWidth = v );
			case "max-height": return OfLength( value, ( x, v ) => x.MaxHeight = v );

			case "font-size": return OfLength( value, ( x, v ) => x.FontSize = v );

			case "font-family":
				var family = value.Split( ',' )[0].Trim().Trim( '"', '\'' );
				return x => x.FontFamily = family;

			case "font-weight":
				int? weight = value switch
				{
					"normal" or "regular" => 400,
					"bold" => 700,
					_ => int.TryParse( value, CultureInfo.InvariantCulture, out var number ) ? number : null
				};
				return weight is null ? null : x => x.FontWeight = weight;

			case "text-decoration":
				if ( value is not ("none" or "underline" or "line-through") ) return null;
				return x =>
				{
					x.Underline = value == "underline";
					x.LineThrough = value == "line-through";
				};

			case "text-align":
				TextFlag? align = value switch
				{
					"left" => TextFlag.LeftCenter,
					"right" => TextFlag.RightCenter,
					"center" => TextFlag.Center,
					_ => null
				};
				return align is null ? null : x => x.TextAlign = align;
		}

		return null;
	}

	delegate void SetEdges( WidgetStyle style, in BoxEdges<float> edges );

	static Action<WidgetStyle> OfColor( string value, Action<WidgetStyle, Color> set )
		=> TryParseColor( value, out var color ) ? x => set( x, color ) : null;

	static Action<WidgetStyle> OfLength( string value, Action<WidgetStyle, float> set )
		=> TryParseLength( value, out var length ) ? x => set( x, length ) : null;

	/// <summary>
	/// One value for every side, or top, right, bottom and left, with any left out the same as the one opposite.
	/// </summary>
	static Action<WidgetStyle> OfEdges( string value, SetEdges set )
	{
		var words = value.Split( (char[])null, StringSplitOptions.RemoveEmptyEntries );
		if ( words.Length is 0 or > 4 ) return null;

		Span<float> values = stackalloc float[4];
		for ( var i = 0; i < words.Length; i++ )
		{
			if ( !TryParseLength( words[i], out values[i] ) ) return null;
		}

		if ( words.Length < 2 ) values[1] = values[0];
		if ( words.Length < 3 ) values[2] = values[0];
		if ( words.Length < 4 ) values[3] = values[1];

		var edges = new BoxEdges<float> { Top = values[0], Right = values[1], Bottom = values[2], Left = values[3] };
		return x => set( x, edges );
	}

	/// <summary>
	/// A width, a style and a colour, in any order.
	/// </summary>
	static Action<WidgetStyle> Border( string value, int side )
	{
		var width = 0f;
		var color = Color.Transparent;
		var style = PenStyle.Solid;

		foreach ( var word in SplitOutsideBrackets( value, ' ' ) )
		{
			var text = word.Trim();
			if ( text.Length == 0 ) continue;

			if ( TryParseBorderStyle( text, out var parsed ) )
			{
				style = parsed;
				continue;
			}

			if ( text == "none" )
			{
				width = 0;
				break;
			}

			if ( TryParseLength( text, out var length ) ) width = length;
			else if ( !TryParseColor( text, out color ) ) return null;
		}

		return x =>
		{
			x.BorderWidth.Set( side, width );
			x.BorderColor.Set( side, color );
			x.BorderStyle.Set( side, style );
		};
	}

	static bool TryParseBorderStyle( string text, out PenStyle style )
	{
		style = text switch
		{
			"dashed" => PenStyle.Dash,
			"dotted" => PenStyle.Dot,
			_ => PenStyle.Solid
		};

		return text == "solid" || style != PenStyle.Solid;
	}

	/// <summary>
	/// A length in UI units. Points are of a 96 dpi display, which is what a unit is.
	/// </summary>
	static bool TryParseLength( string text, out float length )
	{
		var scale = 1f;

		if ( text.EndsWith( "px", StringComparison.OrdinalIgnoreCase ) ) text = text[..^2];
		else if ( text.EndsWith( "pt", StringComparison.OrdinalIgnoreCase ) ) (text, scale) = (text[..^2], 96f / 72f);
		else if ( text.EndsWith( "em", StringComparison.OrdinalIgnoreCase ) ) (text, scale) = (text[..^2], 11);

		if ( !float.TryParse( text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out length ) ) return false;
		length *= scale;
		return true;
	}

	static bool TryParseColor( string text, out Color color )
	{
		color = default;

		// Alpha here has always been out of 255, unless it's a fraction
		if ( text.StartsWith( "rgb", StringComparison.OrdinalIgnoreCase ) && text.IndexOf( '(' ) is > 0 and var open && text.EndsWith( ')' ) )
		{
			var words = text[(open + 1)..^1].Split( ',', StringSplitOptions.TrimEntries );
			if ( words.Length is not (3 or 4) ) return false;

			Span<float> values = [0, 0, 0, 255];
			for ( var i = 0; i < words.Length; i++ )
			{
				if ( !float.TryParse( words[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i] ) ) return false;
			}

			if ( words.Length == 4 && (values[3] is > 0 and < 1 || words[3].Contains( '.' ) || words[3] == "1") ) values[3] *= 255;

			color = new Color( values[0] / 255, values[1] / 255, values[2] / 255, values[3] / 255 );
			return true;
		}

		if ( Color.Parse( text ) is not { } parsed ) return false;
		color = parsed;
		return true;
	}

	static List<string> SplitOutsideBrackets( string text, char separator )
	{
		var parts = new List<string>();
		var depth = 0;
		var start = 0;

		for ( var i = 0; i < text.Length; i++ )
		{
			if ( text[i] == '(' ) depth++;
			else if ( text[i] == ')' ) depth--;
			else if ( text[i] == separator && depth == 0 )
			{
				parts.Add( text[start..i] );
				start = i + 1;
			}
		}

		parts.Add( text[start..] );
		return parts;
	}
}
