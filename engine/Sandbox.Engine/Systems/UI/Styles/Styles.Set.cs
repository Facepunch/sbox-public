using System.Collections.Immutable;
using System.Text;

namespace Sandbox.UI
{
	public partial class Styles
	{
		public override bool Set( string property, string value )
		{
			property = StyleParser.GetPropertyFromAlias( property );

			// We don't implement !important cascade priority, but the declaration should still apply
			// rather than be dropped - so strip a trailing !important before parsing the value.
			if ( value != null )
			{
				var trimmed = value.TrimEnd();
				if ( trimmed.EndsWith( "!important", System.StringComparison.OrdinalIgnoreCase ) )
					value = trimmed.Substring( 0, trimmed.Length - "!important".Length ).TrimEnd();
			}

			// CSS-wide keywords (inherit/initial/unset/revert) apply to any property and depend on the
			// parent / initial values, so we record them and resolve them later during the cascade.
			// Only intercept properties that map to a single field - shorthands like 'flex' use
			// 'initial'/'none'/'auto' as their own keyword values and handle them below.
			if ( IsCssWideKeyword( value, out var cssWide ) && MarkCssWide( property, cssWide ) )
				return true;

			if ( !SetProperty( property, value ) ) return false;

			// Only a valid declaration supersedes an earlier CSS-wide keyword.
			ClearCssWide( property );
			return true;
		}

		bool SetProperty( string property, string value )
		{
			// 'currentColor' (even nested inside a shorthand) parses to a sentinel that resolves to the
			// element's computed colour after the cascade; flag it so that resolution pass runs.
			if ( value != null && value.Length >= 12 && value.Contains( "currentcolor", System.StringComparison.OrdinalIgnoreCase ) )
				HasCurrentColor = true;

			switch ( property )
			{
				case "transition":
				case "transition-delay":
				case "transition-duration":
				case "transition-property":
				case "transition-timing-function":
					Transitions = TransitionDesc.ParseProperty( property, value, Transitions );
					return true;

				case "display":
					return SetDisplay( value );

				case "opacity":
					return SetOpacity( value );

				case "pointer-events":
					return SetPointerEvents( value );

				case "position":
					return SetPosition( value );

				case "isolation":
					return SetIsolation( value );

				case "flex-direction":
					return SetFlexDirction( value );

				case "justify-content":
					return SetJustifyContent( value );

				case "flex-wrap":
					return SetFlexWrap( value );

				case "flex":
					return SetFlex( value );

				case "flex-flow":
					return SetFlexFlow( value );

				case "gap":
					return SetGap( value );

				case "padding":
					return SetPadding( value );

				case "margin":
					return SetMargin( value );

				case "inset":
					return SetInset( value );

				// Logical box shorthands (block = vertical, inline = horizontal in the default direction).
				case "margin-block":
					return SetAxis( value, v => MarginTop = v, v => MarginBottom = v );
				case "margin-inline":
					return SetAxis( value, v => MarginLeft = v, v => MarginRight = v );
				case "padding-block":
					return SetAxis( value, v => PaddingTop = v, v => PaddingBottom = v );
				case "padding-inline":
					return SetAxis( value, v => PaddingLeft = v, v => PaddingRight = v );
				case "inset-block":
					return SetAxis( value, v => Top = v, v => Bottom = v );
				case "inset-inline":
					return SetAxis( value, v => Left = v, v => Right = v );

				case "border-radius":
					return SetBorderRadius( value );

				case "border-shape":
					return SetBorderShape( value );

				case "border-top-left-radius":
					return SetCornerRadius( value, v => BorderTopLeftRadius = v, v => BorderTopLeftRadiusV = v );
				case "border-top-right-radius":
					return SetCornerRadius( value, v => BorderTopRightRadius = v, v => BorderTopRightRadiusV = v );
				case "border-bottom-right-radius":
					return SetCornerRadius( value, v => BorderBottomRightRadius = v, v => BorderBottomRightRadiusV = v );
				case "border-bottom-left-radius":
					return SetCornerRadius( value, v => BorderBottomLeftRadius = v, v => BorderBottomLeftRadiusV = v );

				case "border":
					return SetBorder( value, w => BorderWidth = w, c => BorderColor = c, s => BorderStyle = s );

				case "border-left":
					return SetBorder( value, w => BorderLeftWidth = w, c => BorderLeftColor = c, s => BorderStyle = s );

				case "border-right":
					return SetBorder( value, w => BorderRightWidth = w, c => BorderRightColor = c, s => BorderStyle = s );

				case "border-top":
					return SetBorder( value, w => BorderTopWidth = w, c => BorderTopColor = c, s => BorderStyle = s );

				case "border-bottom":
					return SetBorder( value, w => BorderBottomWidth = w, c => BorderBottomColor = c, s => BorderStyle = s );

				case "border-style":
					return SetBorderStyle( value );

				case "border-image":
					return SetBorderImage( value );

				case "border-color":
					Color? borderColor = Color.Parse( value );
					BorderColor = borderColor;
					return borderColor.HasValue;

				case "border-width":
					return SetBorderWidth( value );

				case "backdrop-filter":
					return SetBackdropFilter( value );

				case "filter":
					return SetFilter( value );

				case "font-weight":
					return SetFontWeight( value );

				case "font-family":
					return SetFontFamily( value );

				case "font":
					return SetFont( value );

				case "font-size":
					return SetFontSize( value );

				case "letter-spacing":
					return SetLetterSpacing( value );

				case "word-spacing":
					return SetWordSpacing( value );

				case "line-height":
					return SetLineHeight( value );

				case "box-shadow":
					return SetShadow( value, ref BoxShadow );

				case "text-shadow":
					return SetShadow( value, ref TextShadow );

				case "filter-drop-shadow":
					return SetShadow( value, ref FilterDropShadow );

				case "align-content":
					AlignContent = GetAlign( value );
					return AlignContent.HasValue;

				case "align-self":
					AlignSelf = GetAlign( value );
					return AlignSelf.HasValue;

				case "align-items":
					AlignItems = GetAlign( value );
					return AlignItems.HasValue;

				case "justify-items":
					JustifyItems = GetAlign( value );
					return JustifyItems.HasValue;

				case "justify-self":
					JustifySelf = GetAlign( value );
					return JustifySelf.HasValue;

				case "place-items":
					return SetPlace( value, v => AlignItems = v, v => JustifyItems = v );

				case "place-self":
					return SetPlace( value, v => AlignSelf = v, v => JustifySelf = v );

				case "grid-auto-flow":
					return SetGridAutoFlow( value );

				case "grid-column":
					return SetGridLine( value, v => GridColumnStart = v, v => GridColumnEnd = v );

				case "grid-row":
					return SetGridLine( value, v => GridRowStart = v, v => GridRowEnd = v );

				case "grid-area":
					return SetGridArea( value );

				case "grid-template":
					return SetGridTemplate( value );

				case "text-align":
					return SetTextAlign( value );

				case "text-overflow":
					return SetTextOverflow( value );

				case "text-filter":
					return SetTextFilter( value );

				case "word-break":
					return SetWordBreak( value );

				case "text-decoration":
					return SetTextDecoration( value );

				case "text-decoration-line":
					return SetTextDecorationLine( value );

				case "text-decoration-skip-ink":
					return SetTextDecorationSkipInk( value );

				case "text-decoration-style":
					return SetTextDecorationStyle( value );

				case "text-stroke":
					return SetTextStroke( value );

				case "text-transform":
					return SetTextTransform( value );

				case "font-style":
					return SetFontStyle( value );

				case "font-variation-settings":
					if ( !UI.FontVariationSettings.TryParse( value, out var settings ) ) return false;
					FontVariationSettings = settings;
					return true;

				case "font-optical-sizing":
					switch ( value?.Trim().ToLowerInvariant() )
					{
						case "auto": FontOpticalSizing = UI.FontOpticalSizing.Auto; return true;
						case "none": FontOpticalSizing = UI.FontOpticalSizing.None; return true;
						default: return false;
					}

				case "font-variant-numeric":
					return SetFontVariantNumeric( value );

				case "white-space":
					return SetWhiteSpace( value );

				case "transform":
					return SetTransform( value );

				case "transform-origin":
					return SetTransformOrigin( value );

				case "perspective-origin":
					return SetPerspectiveOrigin( value );

				case "background":
					return SetBackground( value );

				case "background-image":
					return SetImage( value, SetBackgroundImageFromTexture, SetBackgroundSize, SetBackgroundRepeat, SetBackgroundAngle, SetBackgroundGradient );

				case "background-size":
					return SetBackgroundSize( value );

				case "background-position":
					return SetBackgroundPosition( value );

				case "background-repeat":
					return SetBackgroundRepeat( value );

				case "background-clip":
					return SetBackgroundClip( value );

				case "background-playback-state":
					BackgroundPlaybackPaused = value == "paused";
					return true;

				case "image-rendering":
					return SetImageRendering( value );

				case "font-color":
					return SetFontColor( value );

				case "caret-color":
					return SetCaretColor( value );

				case "animation-iteration-count":
					if ( value == "infinite" )
					{
						AnimationIterationCount = float.PositiveInfinity;
						return true;
					}
					break;

				case "animation":
					return SetAnimation( value );

				case "mask":
					return SetMask( value );

				case "mask-image":
					return SetImage( value, SetMaskImageFromTexture, SetMaskSize, SetMaskRepeat, SetMaskAngle );

				case "mask-mode":
					return SetMaskMode( value );

				case "mask-size":
					return SetMaskSize( value );

				case "mask-repeat":
					return SetMaskRepeat( value );

				case "mask-position":
					return SetMaskPosition( value );

				case "mask-scope":
					return SetMaskScope( value );

				case "font-smooth":
					return SetFontSmooth( value );

				case "object-fit":
					return SetObjectFit( value );

				case "outline":
					return SetOutline( value );
			}

			return base.Set( property, value );
		}

		enum EBorderImageParseType
		{
			ParseSlice,
			ParseWidth
		};

		bool SetFontColor( string value )
		{
			Color? fontColor = Color.Parse( value );
			if ( fontColor.HasValue )
			{
				FontColor = fontColor;
				return true;
			}

			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			if ( GetTokenValueUnderParenthesis( p, "linear-gradient", out string gradient ) )
			{
				SetTextGradientLinear( gradient );
				return true;
			}

			if ( GetTokenValueUnderParenthesis( p, "radial-gradient", out string radialGradint ) )
			{
				SetTextGradientRadial( radialGradint );
				return true;
			}

			return false;
		}

		bool SetCaretColor( string value )
		{
			Color? caretColor = Color.Parse( value );
			if ( caretColor.HasValue )
			{
				CaretColor = caretColor;
				return true;
			}

			return false;
		}

		bool SetBorderTexture( Lazy<Texture> t )
		{
			OnPropertySet( "border-image-source" );
			_borderImageSource = t;
			return true;
		}

		bool SetBorderImage( string value )
		{
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();

			if ( !SetImage( p.Text, SetBorderTexture ) )
				throw new Exception( "Expected image as first border-image parameter." );

			p.Pointer += p.ReadUntilOrEnd( ")" ).Length + 1;

			List<Length> borderSliceList = new List<Length>();
			List<Length> borderWidthList = new List<Length>();

			EBorderImageParseType parseType = EBorderImageParseType.ParseSlice;

			while ( !p.IsEnd )
			{
				if ( p.Is( "stretch", 0, true ) )
				{
					p.Pointer += "stretch".Length;
					BorderImageRepeat = UI.BorderImageRepeat.Stretch;
				}
				else if ( p.Is( "round", 0, true ) )
				{
					p.Pointer += "round".Length;
					BorderImageRepeat = UI.BorderImageRepeat.Round;
				}
				else if ( p.Is( "fill", 0, true ) )
				{
					p.Pointer += "fill".Length;
					BorderImageFill = UI.BorderImageFill.Filled;
				}
				else if ( p.Is( "/", 0, true ) )
				{
					p.Pointer++;

					//Needs to have at least one element before we do it
					if ( borderSliceList.Count == 0 )
						throw new Exception( "border-image needs at least one value before splitting ('/')" );

					//We don't support anything else
					if ( parseType == EBorderImageParseType.ParseWidth )
						throw new Exception( "border-image only supports up to slice and width params for splitting('/')" );

					parseType++;

				}
				else if ( p.TryReadLength( out Length lengthValue ) )
				{
					switch ( parseType )
					{
						case EBorderImageParseType.ParseSlice:
							borderSliceList.Add( lengthValue );
							break;
						case EBorderImageParseType.ParseWidth:
							borderWidthList.Add( lengthValue );
							break;
					}
				}


				if ( p.IsEnd )
					break;

				p.Pointer++;
				p.SkipWhitespaceAndNewlines();
			}

			//Parse our border slice pixel sizes
			switch ( borderSliceList.Count )
			{
				// 33.3% of texture size
				case 0:
					BorderImageWidthLeft = BorderImageWidthRight = BorderImageWidthTop = BorderImageWidthBottom = BorderImageSource.Width / 3.0f;
					break;

				//Uniform
				case 1:
					BorderImageWidthLeft = BorderImageWidthRight = BorderImageWidthTop = BorderImageWidthBottom = borderSliceList[0];
					break;

				// Top-Bottom and Left-Right
				case 2:
					BorderImageWidthTop = BorderImageWidthBottom = borderSliceList[0];
					BorderImageWidthLeft = BorderImageWidthRight = borderSliceList[1];
					break;

				// Top, Left-Right and Bottom
				case 3:
					BorderImageWidthTop = borderSliceList[0];
					BorderImageWidthLeft = BorderImageWidthRight = borderSliceList[1];
					BorderImageWidthBottom = borderSliceList[2];
					break;

				// Top, Right, Bottom, Left
				case 4:
					BorderImageWidthTop = borderSliceList[0];
					BorderImageWidthRight = borderSliceList[1];
					BorderImageWidthBottom = borderSliceList[2];
					BorderImageWidthLeft = borderSliceList[3];
					break;
			}

			//Parse our border width pixel sizes, we re use BorderWidth so we don't need to pass another uniform to the shader
			switch ( borderWidthList.Count )
			{
				//Just copy whwatever is on slice if nothing is set
				case 0:
					BorderLeftWidth = BorderImageWidthLeft;
					BorderRightWidth = BorderImageWidthRight;
					BorderTopWidth = BorderImageWidthTop;
					BorderBottomWidth = BorderImageWidthBottom;
					break;

				//Uniform
				case 1:
					BorderLeftWidth = BorderRightWidth = BorderTopWidth = BorderBottomWidth = borderWidthList[0];
					break;

				// Top-Bottom and Left-Right
				case 2:
					BorderTopWidth = BorderBottomWidth = borderWidthList[0];
					BorderLeftWidth = BorderRightWidth = borderWidthList[1];
					break;

				// Top, Left-Right and Bottom
				case 3:
					BorderTopWidth = borderWidthList[0];
					BorderLeftWidth = BorderRightWidth = borderWidthList[1];
					BorderBottomWidth = borderWidthList[2];
					break;

				// Top, Right, Bottom, Left
				case 4:
					BorderTopWidth = borderWidthList[0];
					BorderRightWidth = borderWidthList[1];
					BorderBottomWidth = borderWidthList[2];
					BorderLeftWidth = borderWidthList[3];
					break;
			}

			return true;
		}

		/// <summary>
		/// One to four lengths in CSS corner order (top-left, top-right, bottom-right, bottom-left), missing ones
		/// repeating like margin. Null when the text isn't lengths.
		/// </summary>
		static Length[] ReadCornerLengths( string value )
		{
			var p = new Parse( value ).SkipWhitespaceAndNewlines();
			var read = new List<Length>( 4 );

			while ( !p.IsEnd && read.Count < 4 && p.TryReadLength( out var l ) )
			{
				read.Add( l );
				p = p.SkipWhitespaceAndNewlines();
			}

			if ( read.Count == 0 || !p.IsEnd )
				return null;

			return read.Count switch
			{
				1 => [read[0], read[0], read[0], read[0]],
				2 => [read[0], read[1], read[0], read[1]],
				3 => [read[0], read[1], read[2], read[1]],
				_ => [read[0], read[1], read[2], read[3]],
			};
		}

		/// <summary>
		/// border-radius: horizontal radii, then optionally "/" and the vertical radii for elliptical corners.
		/// </summary>
		bool SetBorderRadius( string value )
		{
			var slash = value.IndexOf( '/' );
			var h = ReadCornerLengths( slash < 0 ? value : value.Substring( 0, slash ) );
			if ( h == null ) return false;

			var v = h;
			if ( slash >= 0 )
			{
				v = ReadCornerLengths( value.Substring( slash + 1 ) );
				if ( v == null ) return false;
			}

			BorderTopLeftRadius = h[0];
			BorderTopRightRadius = h[1];
			BorderBottomRightRadius = h[2];
			BorderBottomLeftRadius = h[3];
			BorderTopLeftRadiusV = v[0];
			BorderTopRightRadiusV = v[1];
			BorderBottomRightRadiusV = v[2];
			BorderBottomLeftRadiusV = v[3];
			return true;
		}

		/// <summary>
		/// A single corner: one length for a circle, two for an ellipse (horizontal then vertical).
		/// </summary>
		static bool SetCornerRadius( string value, Action<Length?> setH, Action<Length?> setV )
		{
			var p = new Parse( value ).SkipWhitespaceAndNewlines();
			if ( !p.TryReadLength( out var h ) ) return false;

			p = p.SkipWhitespaceAndNewlines();
			var v = h;
			if ( !p.IsEnd && !p.TryReadLength( out v ) ) return false;
			if ( !p.SkipWhitespaceAndNewlines().IsEnd ) return false;

			setH( h );
			setV( v );
			return true;
		}

		bool SetBorderShape( string value )
		{
			value = value?.Trim();
			if ( string.Equals( value, "none", StringComparison.OrdinalIgnoreCase ) ) { BorderShape = UI.BorderShape.None; return true; }
			if ( value != null && value.StartsWith( "circle(", StringComparison.OrdinalIgnoreCase ) && value[^1] == ')' )
				return SetCircleBorderShape( value.Substring( 7, value.Length - 8 ) );
			if ( value == null || !value.StartsWith( "polygon(", StringComparison.OrdinalIgnoreCase ) || value[^1] != ')' ) return false;

			var contents = value.Substring( 8, value.Length - 9 );
			UI.BorderShape.PointBuffer points = default;
			int pointCount = 0;
			int start = 0, depth = 0;
			for ( int i = 0; i <= contents.Length; i++ )
			{
				if ( i < contents.Length ) { if ( contents[i] == '(' ) depth++; else if ( contents[i] == ')' ) depth--; if ( contents[i] != ',' || depth != 0 ) continue; }
				if ( depth != 0 || pointCount == UI.BorderShape.MaxPoints ) return false;
				var p = new Parse( contents.Substring( start, i - start ) ).SkipWhitespaceAndNewlines();
				if ( !p.TryReadLength( out var x ) ) return false; p = p.SkipWhitespaceAndNewlines();
				if ( !p.TryReadLength( out var y ) ) return false; p = p.SkipWhitespaceAndNewlines();
				if ( !p.IsEnd ) return false;
				points[pointCount++] = new BorderShapePoint( x, y ); start = i + 1;
			}
			if ( pointCount < 3 ) return false;
			BorderShape = new UI.BorderShape( points[..pointCount] ); return true;
		}

		bool SetCircleBorderShape( string contents )
		{
			var p = new Parse( contents ).SkipWhitespaceAndNewlines();
			Length? radius = null; Length cx = Length.Percent( 50 ).Value; Length cy = cx;
			if ( p.IsEnd ) { BorderShape = new UI.BorderShape( radius, cx, cy ); return true; }
			if ( !p.Is( "at", 0, true ) )
			{
				if ( !p.TryReadLength( out var r ) || (r.Unit != LengthUnit.Expression && r.Value < 0) ) return false;
				radius = r; p = p.SkipWhitespaceAndNewlines();
				if ( p.IsEnd ) { BorderShape = new UI.BorderShape( radius, cx, cy ); return true; }
			}
			if ( !p.Is( "at", 0, true ) ) return false;
			p.Pointer += 2; if ( !p.IsEnd && !p.IsWhitespace && !p.IsNewline ) return false; p = p.SkipWhitespaceAndNewlines();
			if ( !p.TryReadLength( out cx ) ) return false; p = p.SkipWhitespaceAndNewlines();
			if ( !p.TryReadLength( out cy ) ) return false; p = p.SkipWhitespaceAndNewlines();
			if ( !p.IsEnd ) return false;
			BorderShape = new UI.BorderShape( radius, cx, cy ); return true;
		}

		bool SetBorderWidth( string value )
		{
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			if ( !p.TryReadLength( out var a ) )
				return false;

			BorderTopWidth = a;
			BorderRightWidth = a;
			BorderBottomWidth = a;
			BorderLeftWidth = a;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var b ) ) return true;

			BorderRightWidth = b;
			BorderLeftWidth = b;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var c ) ) return true;

			BorderBottomWidth = c;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var d ) ) return true;

			BorderLeftWidth = d;

			return true;
		}

		bool SetMask( string value )
		{
			/*
			 * mask: <mask-reference> || <position> [ / <bg-size> ]? ||<repeat-style> || <geometry-box> || [ <geometry-box> | no-clip ] || <compositing-operator> || <masking-mode>
			 * https://developer.mozilla.org/en-US/docs/Web/CSS/mask#formal_syntax
			 * 
			 * mask: url(mask.png);
			 * mask: url(mask.png) luminance;
			 * mask: url(mask.png) 100px 200px;
			 * mask: url(mask.png) 100px 200px/50px 100px;
			 * mask: url(mask.png) repeat-x;
			 * mask: url(mask.png) 50% 50% / contain no-repeat border-box luminance;
			 */

			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			//
			// <mask-reference>
			//
			if ( !SetImage( p.Text, SetMaskImageFromTexture, SetMaskSize, SetMaskRepeat, SetMaskAngle ) )
				throw new Exception( "Expected image as first border-image parameter." );

			p.Pointer += p.ReadUntilOrEnd( ")" ).Length + 1;
			p = p.SkipWhitespaceAndNewlines();

			//
			// <position> [ / <bg-size> ]?
			//
			p.TryReadPositionAndSize( out var positionX, out var positionY, out var sizeX, out var sizeY );
			MaskPositionX = positionX;
			MaskPositionY = positionY;
			if ( sizeX.Unit != LengthUnit.Auto ) MaskSizeX = sizeX;
			if ( sizeY.Unit != LengthUnit.Auto ) MaskSizeY = sizeY;

			//
			// <repeat-style>
			//
			if ( p.TryReadRepeat( out var repeat ) )
				SetMaskRepeat( repeat );

			//
			// <masking-mode>
			//
			if ( p.TryReadMaskMode( out var maskMode ) )
				SetMaskMode( maskMode );

			return true;
		}

		bool SetFlex( string value )
		{
			/*
			 * flex: none | [ <'flex-grow'> <'flex-shrink'>? || <'flex-basis'> ]
			 * https://drafts.csswg.org/css-flexbox/#flex-property
			 */

			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			int floatCount = 0;

			while ( !p.IsEnd )
			{
				var word = p.ReadWord( " ", true ).ToLower();
				p.Pointer -= word.Length;

				if ( word == "none" )
				{
					// "none" expands to 0 0 auto
					FlexShrink ??= 0;
					FlexGrow ??= 0;
					FlexBasis = Length.Auto;

					return true;
				}
				else if ( word == "auto" )
				{
					// "auto" expands to 1 1 auto
					FlexShrink ??= 1;
					FlexGrow ??= 1;
					FlexBasis = Length.Auto;

					return true;
				}
				else if ( word == "initial" )
				{
					// "initial" expands to 0 1 auto
					FlexGrow ??= 0;
					FlexShrink ??= 1;
					FlexBasis = Length.Auto;

					return true;
				}
				else
				{
					var maybeLength = p;
					var maybeFloat = p.ReadUntilWhitespaceOrNewlineOrEnd();

					// TryReadFloat eats lengths, TryReadLength eats floats
					// settle it with this
					if ( float.TryParse( maybeFloat, out float val ) )
					{
						if ( floatCount == 0 )
						{
							FlexGrow = val;

							// A single <number> expands to <number> 1 0; a later shrink/basis overrides these.
							FlexShrink = 1;
							FlexBasis = 0;
						}
						else if ( floatCount == 1 )
						{
							FlexShrink = val;
						}
						else
						{
							// The third value is the flex-basis (eg the 0 in "1 1 0").
							FlexBasis = Length.Pixels( val );
						}

						floatCount++;
					}
					else if ( maybeLength.TryReadLength( out var len ) )
					{
						FlexGrow ??= 0;
						FlexShrink ??= 1;
						FlexBasis = len;
						return true;
					}
					else
					{
						Log.Error( $"Couldn't parse flex {value} - expected a float or length" );
						return false;
					}
				}

				p.SkipWhitespaceAndNewlines();
			}

			return true;
		}


		bool SetFilterBorderWrap( string value )
		{
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();

			while ( !p.IsEnd )
			{
				if ( p.TryReadLength( out var lengthValue ) )
					FilterBorderWidth = lengthValue;
				else if ( p.TryReadColor( out var colorValue ) )
					FilterBorderColor = colorValue;
				else
					return false;

				p = p.SkipWhitespaceAndNewlines();
			}

			return true;
		}

		/// <summary>
		/// Parses a border shorthand. There is one style shared by all sides, so none and hidden zero the
		/// side's width instead of hiding every side, and a visible keyword sets the shared style.
		/// </summary>
		bool SetBorder( string value, Action<Length?> setWidth, Action<Color?> setColor, Action<BorderStyle> setStyle )
		{
			var p = new Parse( value ).SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;
			Length? width = null;
			Color? color = null;
			BorderStyle? style = null;
			while ( !p.IsEnd )
			{
				if ( p.TryReadLineStyle( out var word ) )
				{
					if ( style.HasValue ) return false;
					style = Enum.Parse<BorderStyle>( word, true );
				}
				else if ( p.TryReadLength( out var length ) )
				{
					if ( width.HasValue || (length.Unit != LengthUnit.Expression && length.Value < 0) ) return false;
					width = length;
				}
				else if ( p.TryReadColor( out var parsedColor ) )
				{
					if ( color.HasValue ) return false;
					color = parsedColor;
				}
				else return false;
				p = p.SkipWhitespaceAndNewlines();
			}

			if ( style is Sandbox.BorderStyle.None or Sandbox.BorderStyle.Hidden ) setWidth( 0 );
			else
			{
				if ( width.HasValue ) setWidth( width );
				if ( style.HasValue ) setStyle( style.Value );
			}
			if ( color.HasValue ) setColor( color );
			return true;
		}

		bool SetPadding( string value )
		{
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			if ( p.TryReadLength( out var a ) )
			{
				Padding = a;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var b ) )
			{
				PaddingLeft = b;
				PaddingRight = b;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var c ) )
			{
				PaddingBottom = c;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var d ) )
			{
				PaddingTop = a;
				PaddingRight = b;
				PaddingBottom = c;
				PaddingLeft = d;
			}

			return true;
		}

		bool SetMargin( string value )
		{
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			if ( p.TryReadLength( out var a ) )
			{
				MarginLeft = a;
				MarginTop = a;
				MarginRight = a;
				MarginBottom = a;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var b ) )
			{
				MarginLeft = b;
				MarginRight = b;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var c ) )
			{
				MarginBottom = c;
			}

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( p.TryReadLength( out var d ) )
			{
				MarginTop = a;
				MarginRight = b;
				MarginBottom = c;
				MarginLeft = d;
			}

			return true;
		}

		bool SetInset( string value )
		{
			// inset: <top> <right> <bottom> <left> (1-4 values), shorthand for top/right/bottom/left.
			var p = new Parse( value );

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			if ( !p.TryReadLength( out var a ) )
				return false;

			Top = a;
			Right = a;
			Bottom = a;
			Left = a;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var b ) ) return true;

			Right = b;
			Left = b;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var c ) ) return true;

			Bottom = c;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd || !p.TryReadLength( out var d ) ) return true;

			Left = d;

			return true;
		}

		bool SetOpacity( string value )
		{
			value = value.Trim();

			// CSS allows a percentage for opacity (50% == 0.5).
			bool isPercent = value.EndsWith( "%" );
			var num = isPercent ? value.Substring( 0, value.Length - 1 ) : value;

			if ( !float.TryParse( num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) )
				return false;

			Opacity = isPercent ? f / 100.0f : f;
			return true;
		}

		bool SetLineHeight( string value )
		{
			value = value.Trim();

			// 'normal' uses the default line height (the text layout treats 100% as 1x the font size).
			if ( value == "normal" )
			{
				LineHeight = Length.Percent( 100 );
				return true;
			}

			// A unitless number is a multiple of the font size (eg 1.5 == 150%). The text layout already
			// applies a percentage line-height as a fraction of the font size, so store it as a percentage.
			if ( float.TryParse( value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mult ) )
			{
				LineHeight = Length.Percent( mult * 100.0f );
				return true;
			}

			// Otherwise a length or percentage (px, %, em, ...).
			LineHeight = Length.Parse( value );
			return LineHeight.HasValue;
		}

		bool SetFontFamily( string value )
		{
			// font-family is a comma-separated stack of fallbacks. We don't resolve fallbacks, so take
			// the first family listed.
			var first = value;
			var comma = value.IndexOf( ',' );
			if ( comma >= 0 )
				first = value.Substring( 0, comma );

			FontFamily = MapGenericFamily( first.Trim().TrimQuoted( true ) );
			return true;
		}

		/// <summary>
		/// Maps a CSS generic font family (serif, sans-serif, monospace, etc.) to a concrete font name.
		/// The font system resolves the name and falls back gracefully if it isn't present, so these are
		/// best-effort - chosen to match on the primary platform and degrade elsewhere. Real family names
		/// pass through unchanged.
		/// </summary>
		static string MapGenericFamily( string family )
		{
			return family.ToLowerInvariant() switch
			{
				"sans-serif" or "system-ui" or "ui-sans-serif" => "Arial",
				"serif" or "ui-serif" => "Times New Roman",
				"monospace" or "ui-monospace" => "Consolas",
				"ui-rounded" => "Poppins",
				"cursive" => "Comic Sans MS",
				"fantasy" => "Impact",
				_ => family
			};
		}

		bool SetFontWeight( string value )
		{
			if ( int.TryParse( value, out var i ) )
			{
				FontWeight = i;
				return true;
			}

			switch ( value )
			{
				case "hairline":
				case "thin":
					FontWeight = 100;
					return true;
				case "ultralight":
				case "extralight":
					FontWeight = 200;
					return true;
				case "light":
					FontWeight = 300;
					return true;
				case "regular":
				case "normal":
					FontWeight = 400;
					return true;
				case "medium":
					FontWeight = 500;
					return true;
				case "demibold":
				case "semibold":
					FontWeight = 600;
					return true;
				case "bold":
					FontWeight = 700;
					return true;
				case "ultabold":
				case "extrabold":
					FontWeight = 800;
					return true;
				case "heavy":
				case "black":
					FontWeight = 900;
					return true;
				case "extrablack":
				case "ultrablack":
					FontWeight = 950;
					return true;

				// TODO: These should change depending on the parents value.
				case "bolder":
					// Parent 100->300 = 400 weight
					// Parent 400->500 = 700 weight
					// Parent 600+ = 900 Weight
					FontWeight = 900;
					return true;

				case "lighter":
					// Parent 100->500 = 100 weight
					// Parent 600->700 = 400 weight
					// Parent 800+ = 700 weight
					FontWeight = 200;
					return true;
			}


			return false;
		}


		bool SetShadow( string value, ref ShadowList shadowList )
		{
			OnPropertySet( ReferenceEquals( shadowList, BoxShadow ) ? "box-shadow" : ReferenceEquals( shadowList, TextShadow ) ? "text-shadow" : "filter-drop-shadow" );
			var p = new Parse( value );

			shadowList.Clear();
			shadowList.IsNone = false;

			if ( p.Is( "none", 0, true ) )
			{
				shadowList.IsNone = true;
				return true;
			}

			while ( !p.IsEnd )
			{
				var shadow = new Shadow();

				p.SkipWhitespaceAndNewlines();

				// Per spec, inset may appear before or after the lengths/color.
				if ( p.TryReadShadowInset( out var insetBefore ) )
				{
					shadow.Inset = insetBefore;
					p.SkipWhitespaceAndNewlines();
				}

				// Color is also allowed to appear before the lengths.
				var gotColorBefore = false;
				if ( !p.IsDigit && p.Current != '-' && p.Current != '.' )
				{
					if ( p.TryReadColor( out var earlyColor ) )
					{
						shadow.Color = earlyColor;
						gotColorBefore = true;
						p.SkipWhitespaceAndNewlines();
					}
				}

				// If we haven't read inset yet, allow it between an early color and the lengths too.
				if ( !shadow.Inset && p.TryReadShadowInset( out var insetMid ) )
				{
					shadow.Inset = insetMid;
					p.SkipWhitespaceAndNewlines();
				}

				if ( !p.TryReadLength( out var x ) )
					return false;

				if ( !p.TryReadLength( out var y ) )
					return false;

				shadow.OffsetX = x.Value;
				shadow.OffsetY = y.Value;

				if ( p.TryReadLength( out var blur ) )
				{
					shadow.Blur = blur.Value;

					if ( p.TryReadLength( out var spread ) )
					{
						shadow.Spread = spread.Value;
					}
				}

				if ( !gotColorBefore && p.TryReadColor( out var color ) )
				{
					shadow.Color = color;
				}

				p.SkipWhitespaceAndNewlines();

				if ( !shadow.Inset && p.TryReadShadowInset( out var inset ) )
				{
					shadow.Inset = inset;
				}

				shadowList.Add( shadow );

				p.SkipWhitespaceAndNewlines();

				if ( p.IsEnd || p.Current != ',' )
					return true;

				p.Pointer++;
				p.SkipWhitespaceAndNewlines();
			}

			return true;
		}

		bool SetTextStroke( string value )
		{
			var p = new Parse( value );

			if ( !p.TryReadLength( out var width ) )
				return false;

			if ( !p.TryReadColor( out var color ) )
				return false;

			TextStrokeWidth = width;
			TextStrokeColor = color;

			return true;
		}

		bool SetDisplay( string value )
		{
			switch ( value )
			{
				case "none":
					Display = DisplayMode.None;
					return true;
				case "flex":
					Display = DisplayMode.Flex;
					return true;
				case "contents":
					Display = DisplayMode.Contents;
					return true;
				case "block":
				case "flow-root":
					Display = DisplayMode.Block;
					return true;
				case "grid":
					Display = DisplayMode.Grid;
					return true;
				case "inline":
					Display = DisplayMode.Inline;
					return true;
				default:
					Log.Warning( $"Unhandled display property: {value}" );
					return false;
			}
		}

		bool SetGridAutoFlow( string value )
		{
			var row = false;
			var column = false;
			var dense = false;

			foreach ( var part in value.Split( ' ', StringSplitOptions.RemoveEmptyEntries ) )
			{
				switch ( part )
				{
					case "row": row = true; break;
					case "column": column = true; break;
					case "dense": dense = true; break;
					default:
						Log.Warning( $"Unhandled grid-auto-flow property: {value}" );
						return false;
				}
			}

			if ( row && column )
			{
				Log.Warning( $"Unhandled grid-auto-flow property: {value}" );
				return false;
			}

			GridAutoFlow = column ? (dense ? UI.GridAutoFlow.ColumnDense : UI.GridAutoFlow.Column) : (dense ? UI.GridAutoFlow.RowDense : UI.GridAutoFlow.Row);
			return true;
		}

		/// <summary>
		/// <c>place-items</c> / <c>place-self</c>: align value, then an optional justify value.
		/// </summary>
		bool SetPlace( string value, Action<Align?> setAlign, Action<Align?> setJustify )
		{
			var parts = value.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			if ( parts.Length is 0 or > 2 ) return false;

			var align = GetAlign( parts[0] );
			var justify = parts.Length == 2 ? GetAlign( parts[1] ) : align;
			if ( !align.HasValue || !justify.HasValue ) return false;

			setAlign( align );
			setJustify( justify );
			return true;
		}

		/// <summary>
		/// <c>grid-column</c> / <c>grid-row</c>: <c>start [ / end ]</c>. A lone named line applies to both
		/// edges, any other lone value leaves the end <c>auto</c> (css-grid-1 §8.4).
		/// </summary>
		bool SetGridLine( string value, Action<string> setStart, Action<string> setEnd )
		{
			var parts = value.Split( '/' );
			if ( parts.Length > 2 ) return false;

			var start = parts[0].Trim();
			if ( start.Length == 0 ) return false;

			string end;
			if ( parts.Length == 2 )
			{
				end = parts[1].Trim();
				if ( end.Length == 0 ) return false;
			}
			else
			{
				end = IsCustomIdent( start ) ? start : "auto";
			}

			setStart( start );
			setEnd( end );
			return true;
		}

		/// <summary>
		/// <c>grid-area</c>: <c>row-start / column-start / row-end / column-end</c>, omitted values copying
		/// the matching named line or falling back to <c>auto</c>.
		/// </summary>
		bool SetGridArea( string value )
		{
			var parts = value.Split( '/' );
			if ( parts.Length is 0 or > 4 ) return false;

			for ( int i = 0; i < parts.Length; i++ )
			{
				parts[i] = parts[i].Trim();
				if ( parts[i].Length == 0 ) return false;
			}

			var rowStart = parts[0];
			var columnStart = parts.Length > 1 ? parts[1] : (IsCustomIdent( rowStart ) ? rowStart : "auto");
			var rowEnd = parts.Length > 2 ? parts[2] : (IsCustomIdent( rowStart ) ? rowStart : "auto");
			var columnEnd = parts.Length > 3 ? parts[3] : (IsCustomIdent( columnStart ) ? columnStart : "auto");

			GridRowStart = rowStart;
			GridColumnStart = columnStart;
			GridRowEnd = rowEnd;
			GridColumnEnd = columnEnd;
			return true;
		}

		/// <summary>
		/// <c>grid-template</c>: <c>none</c> or <c>rows / columns</c>. Area strings aren't supported.
		/// </summary>
		bool SetGridTemplate( string value )
		{
			if ( value == "none" )
			{
				GridTemplateRows = "none";
				GridTemplateColumns = "none";
				return true;
			}

			var parts = value.Split( '/' );
			if ( parts.Length != 2 ) return false;

			GridTemplateRows = parts[0].Trim();
			GridTemplateColumns = parts[1].Trim();
			return true;
		}

		static bool IsCustomIdent( string s )
		{
			if ( s.Length == 0 || char.IsDigit( s[0] ) || s[0] == '-' ) return false;
			if ( s is "auto" or "span" ) return false;
			foreach ( var c in s ) if ( !(char.IsLetterOrDigit( c ) || c == '-' || c == '_') ) return false;
			return true;
		}

		bool SetPointerEvents( string value )
		{
			switch ( value )
			{
				case "auto":
					PointerEvents = null;
					return true;
				case "none":
					PointerEvents = UI.PointerEvents.None;
					return true;
				case "all":
					PointerEvents = UI.PointerEvents.All;
					return true;
				default:
					Log.Warning( $"Unhandled pointer-events value: {value} (expected auto, none, all)" );
					return false;
			}
		}

		bool SetPosition( string value )
		{
			switch ( value )
			{
				case "static":
					Position = PositionMode.Static;
					return true;
				case "absolute":
					Position = PositionMode.Absolute;
					return true;
				case "fixed":
					Position = PositionMode.Fixed;
					return true;
				case "relative":
					Position = PositionMode.Relative;
					return true;
				default:
					Log.Warning( $"Unhandled position property: {value}" );
					return false;
			}
		}


		bool SetIsolation( string value )
		{
			switch ( value )
			{
				case "auto":
					Isolation = UI.Isolation.Auto;
					return true;
				case "isolate":
					Isolation = UI.Isolation.Isolate;
					return true;
				default:
					Log.Warning( $"Unhandled isolation property: {value}" );
					return false;
			}
		}


		bool SetFlexDirction( string value )
		{
			switch ( value )
			{
				case "column":
					FlexDirection = UI.FlexDirection.Column;
					return true;
				case "column-reverse":
					FlexDirection = UI.FlexDirection.ColumnReverse;
					return true;
				case "row":
					FlexDirection = UI.FlexDirection.Row;
					return true;
				case "row-reverse":
					FlexDirection = UI.FlexDirection.RowReverse;
					return true;
				default:
					Log.Warning( $"Unhandled flex-direction property: {value}" );
					return false;
			}
		}

		bool SetFlexWrap( string value )
		{
			switch ( value )
			{
				case "nowrap":
					FlexWrap = Wrap.NoWrap;
					return true;
				case "wrap":
					FlexWrap = Wrap.Wrap;
					return true;
				case "wrap-reverse":
					FlexWrap = Wrap.WrapReverse;
					return true;
				default:
					Log.Warning( $"Unhandled flex-wrap property: {value}" );
					return false;
			}
		}

		bool SetGap( string value )
		{
			// gap =
			//  < 'row-gap' > < 'column-gap' >?

			// 'normal' is the initial value - for our flex layout that means no gap.
			if ( value.Trim() == "normal" )
			{
				RowGap = 0;
				ColumnGap = 0;
				return true;
			}

			var p = new Parse( value );

			if ( !p.TryReadLength( out var gap ) )
				return false;

			RowGap = gap;
			ColumnGap = gap;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return true;

			if ( !p.TryReadLength( out var colGap ) )
				return false;

			ColumnGap = colGap;

			return true;
		}

		bool SetJustifyContent( string value )
		{
			switch ( value )
			{
				case "flex-start":
				case "start":
				case "left":
					JustifyContent = UI.Justify.FlexStart;
					return true;
				case "normal":
				case "stretch":
					JustifyContent = UI.Justify.Stretch;
					return true;
				case "center":
					JustifyContent = UI.Justify.Center;
					return true;
				case "flex-end":
				case "end":
				case "right":
					JustifyContent = UI.Justify.FlexEnd;
					return true;
				case "space-between":
					JustifyContent = UI.Justify.SpaceBetween;
					return true;
				case "space-around":
					JustifyContent = UI.Justify.SpaceAround;
					return true;
				case "space-evenly":
					JustifyContent = UI.Justify.SpaceEvenly;
					return true;
				default:
					Log.Warning( $"Unhandled justify-content property: {value}" );
					return false;
			}
		}

		private Align? GetAlign( string value )
		{
			switch ( value )
			{
				case "auto": return Align.Auto;
				case "flex-end":
				case "end":
				case "self-end": return Align.FlexEnd;
				case "flex-start":
				case "start":
				case "self-start": return Align.FlexStart;
				case "center": return Align.Center;
				case "stretch":
				case "normal": return Align.Stretch;
				case "space-between": return Align.SpaceBetween;
				case "space-around": return Align.SpaceAround;
				case "space-evenly": return Align.SpaceEvenly;
				case "baseline": return Align.Baseline;
				default:
					Log.Warning( $"Unhandled align property: {value}" );
					return null;
			}
		}

		bool SetTextAlign( string value )
		{
			switch ( value )
			{
				case "center":
					TextAlign = UI.TextAlign.Center;
					return true;
				case "left":
				case "start":
					TextAlign = UI.TextAlign.Left;
					return true;
				case "right":
				case "end":
					TextAlign = UI.TextAlign.Right;
					return true;
				case "justify":
					TextAlign = UI.TextAlign.Justify;
					return true;
				default:
					Log.Warning( $"Unhandled text-align property: {value}" );
					return false;
			}
		}

		bool SetTextOverflow( string value )
		{
			switch ( value )
			{
				case "ellipsis":
					TextOverflow = UI.TextOverflow.Ellipsis;
					return true;
				case "clip":
					TextOverflow = UI.TextOverflow.Clip;
					return true;
				default:
					Log.Warning( $"Unhandled text-overflow property: {value}" );
					return false;
			}
		}

		bool SetTextFilter( string value )
		{
			switch ( value )
			{
				case "linear":
				case "bilinear":
					TextFilter = Rendering.FilterMode.Bilinear;
					return true;
				case "point":
					TextFilter = Rendering.FilterMode.Point;
					return true;
				case "trilinear":
					TextFilter = Rendering.FilterMode.Trilinear;
					return true;
				case "anisotropic":
					TextFilter = Rendering.FilterMode.Anisotropic;
					return true;
				default:
					Log.Warning( $"Unhandled text-filter property: {value}" );
					return false;
			}
		}

		bool SetWordBreak( string value )
		{
			switch ( value )
			{
				case "normal":
				// break-word breaks an over-long word only when it would overflow, which is exactly what
				// our normal (word) breaking already does - the layout character-breaks a word that
				// can't fit on a line.
				case "break-word":
					WordBreak = UI.WordBreak.Normal;
					return true;
				// keep-all should suppress breaking (mainly between CJK characters) and let text overflow
				// instead. The text layout has no such mode - it always breaks on overflow - so this is
				// accepted but currently does nothing different from normal.
				case "keep-all":
					WordBreak = UI.WordBreak.Normal;
					return true;
				case "break-all":
					WordBreak = UI.WordBreak.BreakAll;
					return true;
				default:
					Log.Warning( $"Unhandled word-break property: {value}" );
					return false;
			}
		}

		UI.TextDecoration GetTextDecorationFromValue( string value )
		{
			var td = UI.TextDecoration.None;

			if ( value.Contains( "underline" ) ) td |= UI.TextDecoration.Underline;
			if ( value.Contains( "line-through" ) ) td |= UI.TextDecoration.LineThrough;
			if ( value.Contains( "overline" ) ) td |= UI.TextDecoration.Overline;

			return td;
		}

		bool SetTextDecoration( string value )
		{
			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			var td = UI.TextDecoration.None;

			while ( !p.IsEnd )
			{
				p = p.SkipWhitespaceAndNewlines();
				if ( p.TryReadLength( out var decorationThickness ) )
				{
					TextDecorationThickness = decorationThickness;
					continue;
				}

				if ( p.TryReadColor( out var decorationColor ) )
				{
					TextDecorationColor = decorationColor;
					continue;
				}

				var subValue = p.ReadWord( null, true );

				if ( subValue == "none" )
				{
					TextDecorationLine = UI.TextDecoration.None;
					continue;
				}

				var textDecoration = GetTextDecorationFromValue( subValue );
				if ( textDecoration != UI.TextDecoration.None )
				{
					td |= textDecoration;
					continue;
				}

				if ( !SetTextDecorationStyle( subValue ) )
				{
					return false;
				}
			}

			if ( td != UI.TextDecoration.None )
			{
				TextDecorationLine = td;
			}

			return true;
		}

		bool SetTextDecorationLine( string value )
		{
			TextDecorationLine = GetTextDecorationFromValue( value );
			return true;
		}

		bool SetTextDecorationSkipInk( string value )
		{
			switch ( value )
			{
				case "auto":
				case "all":
					TextDecorationSkipInk = UI.TextSkipInk.All;
					return true;
				case "none":
					TextDecorationSkipInk = UI.TextSkipInk.None;
					return true;
				default:
					Log.Warning( $"Unhandled text-decoration-skip-ink property: {value}" );
					return false;
			}
		}

		bool SetTextDecorationStyle( string value )
		{
			switch ( value )
			{
				case "solid":
					TextDecorationStyle = UI.TextDecorationStyle.Solid;
					return true;
				case "double":
					TextDecorationStyle = UI.TextDecorationStyle.Double;
					return true;
				case "dotted":
					TextDecorationStyle = UI.TextDecorationStyle.Dotted;
					return true;
				case "dashed":
					TextDecorationStyle = UI.TextDecorationStyle.Dashed;
					return true;
				case "wavy":
					TextDecorationStyle = UI.TextDecorationStyle.Wavy;
					return true;
				default:
					Log.Warning( $"Unhandled text-decoration-style property: {value}" );
					return false;
			}
		}

		bool SetFontStyle( string value )
		{
			var fs = UI.FontStyle.None;

			if ( value.Contains( "italic" ) ) fs |= UI.FontStyle.Italic;
			if ( value.Contains( "oblique" ) ) fs |= UI.FontStyle.Oblique;

			FontStyle = fs;
			return true;
		}

		bool SetFontVariantNumeric( string value )
		{
			switch ( value.Trim().ToLowerInvariant() )
			{
				case "normal":
					FontVariantNumeric = UI.FontVariantNumeric.Normal;
					return true;
				case "tabular-nums":
					FontVariantNumeric = UI.FontVariantNumeric.TabularNums;
					return true;
				default:
					Log.Warning( $"Unhandled font-variant-numeric property: {value}" );
					return false;
			}
		}

		bool SetWhiteSpace( string value )
		{
			switch ( value )
			{
				case "normal":
					WhiteSpace = UI.WhiteSpace.Normal;
					break;
				case "nowrap":
					WhiteSpace = UI.WhiteSpace.NoWrap;
					break;
				case "pre-line":
					WhiteSpace = UI.WhiteSpace.PreLine;
					break;
				case "pre":
					WhiteSpace = UI.WhiteSpace.Pre;
					break;
				case "pre-wrap":
					WhiteSpace = UI.WhiteSpace.PreWrap;
					break;
				case "break-spaces":
					WhiteSpace = UI.WhiteSpace.BreakSpaces;
					break;
				default:
					Log.Warning( $"Unhandled white-space property: {value}" );
					return false;
			}
			return true;
		}

		bool SetTextTransform( string value )
		{
			switch ( value )
			{
				case "capitalize":
					TextTransform = UI.TextTransform.Capitalize;
					return true;
				case "uppercase":
					TextTransform = UI.TextTransform.Uppercase;
					return true;
				case "lowercase":
					TextTransform = UI.TextTransform.Lowercase;
					return true;
				case "none":
					TextTransform = UI.TextTransform.None;
					return true;
				default:
					Log.Warning( $"Unhandled text-transform property: {value}" );
					return false;
			}
		}

		bool SetTransformOrigin( string value )
		{
			if ( !TryParseOrigin( value, out var x, out var y ) )
				return false;

			TransformOriginX = x;
			TransformOriginY = y;
			return true;
		}

		enum OriginAxis
		{
			None,
			Horizontal,
			Vertical
		}

		static OriginAxis GetOriginAxis( Parse p )
		{
			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return OriginAxis.None;

			return p.ReadWord( null, true ).ToLowerInvariant() switch
			{
				"left" or "right" => OriginAxis.Horizontal,
				"top" or "bottom" => OriginAxis.Vertical,
				_ => OriginAxis.None
			};
		}

		/// <summary>
		/// Parses a transform-origin or perspective-origin position. Like CSS, keywords pick their own
		/// axis, so "bottom left" and "left bottom" are the same point. A single length still sets both axes.
		/// </summary>
		static bool TryParseOrigin( string value, out Length x, out Length y )
		{
			var center = new Length { Unit = LengthUnit.Center };
			var p = new Parse( value );

			x = default;
			y = default;

			var axisA = GetOriginAxis( p );
			if ( !p.TryReadLength( out var a ) )
				return false;

			var axisB = GetOriginAxis( p );
			if ( !p.TryReadLength( out var b ) )
			{
				x = axisA == OriginAxis.Vertical ? center : a;
				y = axisA == OriginAxis.Horizontal ? center : a;
				return true;
			}

			// "left right" or "top bottom" isn't a position
			if ( axisA != OriginAxis.None && axisA == axisB )
				return false;

			if ( axisA == OriginAxis.Vertical || axisB == OriginAxis.Horizontal )
				(a, b) = (b, a);

			x = a;
			y = b;
			return true;
		}

		bool SetTransform( string value )
		{
			if ( string.IsNullOrEmpty( value ) || value == "none" )
			{
				// Reset to the identity transform (non-null) so it overrides a transform from a less
				// specific rule, rather than leaving that one to show through.
				Transform = new PanelTransform();
				return true;
			}

			var t = new PanelTransform();
			t.Parse( value );

			Transform = t;

			return true;
		}

		bool SetPerspectiveOrigin( string value )
		{
			if ( !TryParseOrigin( value, out var x, out var y ) )
				return false;

			PerspectiveOriginX = x;
			PerspectiveOriginY = y;
			return true;
		}

		bool GetTokenValueUnderParenthesis( Parse p, string tokenName, out string result )
		{
			if ( p.Is( tokenName, 0, true ) )
			{
				p.Pointer += tokenName.Length;
				p = p.SkipWhitespaceAndNewlines();

				if ( p.Current != '(' ) throw new System.Exception( "Expected ( after " + tokenName );

				p.Pointer++;

				int stack = 1;
				var wordStart = p;

				// Test before stepping, so an empty "url()" closes on the very first
				// character instead of running off the end.
				while ( !p.IsEnd )
				{
					if ( p.Current == '(' ) stack++;
					else if ( p.Current == ')' && --stack == 0 ) break;

					p.Pointer++;
				}

				if ( stack > 0 ) throw new System.Exception( "Expected ) after " + tokenName );

				result = wordStart.Read( p.Pointer - wordStart.Pointer );
				return true;
			}
			result = "";
			return false;
		}

		bool SetBackground( string value )
		{
			/*
			 * We support a version of the "background" syntax that consists only of
			 * the final background layer; we also omit:
			 * - background-attachment
			 * - background-origin
			 * 
			 * so our syntax can be defined as:
			 * background: <bg-image> || <bg-position> [ / <bg-size> ]? || <repeat-style> || <box> || <'background-color'>
			 * https://drafts.csswg.org/css-backgrounds/#the-background
			 */

			// The shorthand resets the background layer to its initial value first, then applies whatever
			// is specified - so "background: #fff" or "background: none" clears an image (and colour) set
			// by a less specific rule, instead of leaving them showing through.
			OnPropertySet( "background-image" );
			OnPropertySet( "background-gradient" );
			_backgroundImage = NoImage;
			BackgroundColor = Color.Transparent;
			BackgroundGradient = default;
			BackgroundClip = UI.BackgroundClip.BorderBox;

			var p = new Parse( value );

			var bgBuilder = new StringBuilder();
			var lengthList = new List<Length>();

			// Values (like linear-gradient(...), #ff00ff, etc.) need special handling - we read those
			// until we reach an end bracket, rather than a space
			int depth = 0;

			while ( !p.IsEnd )
			{
				p.SkipWhitespaceAndNewlines();

				var part = p.ReadWord( " ", true );

				depth += part.Count( x => x == '(' );

				if ( depth > 0 )
				{
					depth -= part.Count( x => x == ')' );
					bgBuilder.Append( part + " " );
				}
				else
				{
					// Ignore separators
					if ( part == "/" ) continue;

					// 'none' just means the (already-reset) empty background.
					if ( part.Equals( "none", System.StringComparison.OrdinalIgnoreCase ) ) continue;

					var length = Length.Parse( part );
					if ( length != null ) lengthList.Add( length!.Value );
					else if ( part == "repeat-x" || part == "repeat-y" || part == "repeat" || part == "space" || part == "round" || part == "no-repeat" )
					{
						//
						// <repeat-style>
						//
						SetBackgroundRepeat( part );
					}
					// <box> - we have no background-origin, so a box value only sets the clip
					else if ( SetBackgroundClip( part ) ) continue;
					else
					{
						// A bare colour token (named colour, #hex, etc.)
						var color = Color.Parse( part );
						if ( color.HasValue )
							BackgroundColor = color.Value;
						else
							Log.Warning( $"Unrecognised part {part} in background" );
					}
				}

				p.SkipWhitespaceAndNewlines();
			}

			//
			// <bg-image> / <background-color>
			//
			string bgSource = bgBuilder.ToString().Trim();

			if ( !string.IsNullOrEmpty( bgSource ) )
			{
				// url()/gradient()/material() are images; anything else parenthesised (rgb()/rgba()/hsl()/hsv())
				// is a colour function.
				bool looksLikeImage = bgSource.StartsWith( "url(" ) || bgSource.Contains( "gradient(" ) || bgSource.Contains( "material(" );
				Color? bgColor = looksLikeImage ? null : Color.Parse( bgSource );

				if ( bgColor.HasValue )
					BackgroundColor = bgColor.Value;
				else
					SetImage( bgSource, SetBackgroundImageFromTexture, SetBackgroundSize, SetBackgroundRepeat, SetBackgroundAngle, SetBackgroundGradient );
			}

			//
			// <bg-position> [ / <bg-size> ]?
			//
			if ( lengthList.Count > 0 )
			{
				// Position X and Y
				BackgroundPositionX = lengthList[0];
				BackgroundPositionY = lengthList[0];

				switch ( lengthList.Count )
				{
					case 2:
					case 3:
						// Size
						BackgroundSizeX = lengthList[1];
						BackgroundSizeY = lengthList[1];

						if ( lengthList.Count == 3 )
						{
							// Position Y
							BackgroundPositionY = lengthList[1];

							// Size
							BackgroundSizeX = lengthList[2];
							BackgroundSizeY = lengthList[2];
						}
						break;
					case 4:
						// Position Y, Size X, Size Y
						BackgroundPositionY = lengthList[1];
						BackgroundSizeX = lengthList[2];
						BackgroundSizeY = lengthList[3];
						break;
				}
			}

			return true;
		}

		bool SetAnimation( string value )
		{
			/* <single-animation> = 
			 *		<time [0s,∞]> || <easing-function> || <time> || <single-animation-iteration-count> || <single-animation-direction> 
			 *		|| <single-animation-fill-mode> || <single-animation-play-state> || [ none | <keyframes-name> ] 
			*/

			var p = new Parse( value );

			//
			// animation: none;
			//
			if ( p.Is( "none", 0, true ) )
			{
				AnimationName = "none";
				return true;
			}

			int timeCount = 0;
			while ( !p.IsEnd )
			{
				p = p.SkipWhitespaceAndNewlines();

				// The first value in each <single-animation> that can be parsed as a <time> is assigned to the animation-duration
				// The second value in each <single-animation> that can be parsed as a <time> is assigned to animation-delay
				if ( p.TryReadTime( out var time ) )
				{
					if ( timeCount == 0 )
						AnimationDuration = time / 1000.0f; // ms to s
					else
						AnimationDelay = time / 1000.0f; // ms to s

					timeCount++;
					continue;
				}

				// When parsing, keywords that are valid for properties other than animation-name whose values were not found earlier
				// in the shorthand must be accepted for those properties rather than for animation-name.
				// respectParens so a functional easing like cubic-bezier(0.16, 1, 0.3, 1) or steps(4, end) - which
				// contain spaces - is read as a single token instead of being split.
				var word = p.ReadWord( null, true, true ).ToLower();

				if ( Utility.Easing.TryGetFunction( word, out _ ) )
				{
					AnimationTimingFunction = word;
				}
				else if ( int.TryParse( word, out int iterationCount ) || word == "infinite" )
				{
					if ( word == "infinite" )
						AnimationIterationCount = float.PositiveInfinity;
					else
						AnimationIterationCount = iterationCount;
				}
				else if ( word == "normal" || word == "reverse" || word == "alternate" || word == "alternate-reverse" )
				{
					AnimationDirection = word;
				}
				else if ( word == "none" || word == "forwards" || word == "backwards" || word == "both" )
				{
					AnimationFillMode = word;
				}
				else if ( word == "running" || word == "paused" )
				{
					AnimationPlayState = word;
				}
				else
				{
					AnimationName = word;
				}
			}

			return true;
		}

		/// <summary>
		/// Shared "no image" sentinel. It's lazy (so it doesn't build the invalid texture until something
		/// actually reads it - important for headless contexts) and a stable reference. Because it's
		/// non-null it overrides an image set by a less specific rule, unlike leaving the field null.
		/// </summary>
		internal static Lazy<Texture> NoImage = new( () => Texture.Invalid );

		/// <param name="value"></param>
		/// <param name="setImage">Optional</param>
		/// <param name="setSize">Optional</param>
		/// <param name="setRepeat">Optional</param>
		/// <param name="setAngle">Optional</param>
		/// <param name="setGradient">Optional - surfaces that can evaluate gradients in the shader. Called with default to clear.</param>
		bool SetImage( string value, Func<Lazy<Texture>, bool> setImage = null, Func<string, bool> setSize = null, Func<string, bool> setRepeat = null, Func<float, bool> setAngle = null, Func<GradientInfo, bool> setGradient = null )
		{
			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			// TODO - support for multiple?

			if ( p.Is( "none", 0, true ) )
			{
				setGradient?.Invoke( default );
				setImage( NoImage );
				return true;
			}

			if ( GetTokenValueUnderParenthesis( p, "url", out string url ) )
			{
				url = url.Trim( ' ', '"', '\'' );
				setGradient?.Invoke( default );

				// An empty url() is a binding whose source hasn't loaded yet - no image,
				// same as "none", rather than a lookup for a blank path.
				setImage( string.IsNullOrWhiteSpace( url ) ? NoImage : new Lazy<Texture>( () =>
				{
					return Texture.Load( url ) ?? Texture.Invalid;
				} ) );

				return true;
			}

			// Gradients evaluate in the pixel shader wherever the surface supports it. The
			// baked textures below are only for the surfaces that don't - masks and
			// border-image - and go away once those move to the shader too.
			if ( GetTokenValueUnderParenthesis( p, "linear-gradient", out string gradient ) )
			{
				if ( setGradient != null )
				{
					setImage?.Invoke( NoImage );
					setGradient( TryParseLinearGradientInfo( gradient, out var gradientInfo ) ? gradientInfo : default );
					return true;
				}

#pragma warning disable CA2000 // Dispose objects before losing scope
				// Ownership of gradientTexture is transferred to the Lazy<Texture> returned via setImage
				var gradientTexture = GenerateLinearGradientTexture( gradient, out var angle );
#pragma warning restore CA2000 // Dispose objects before losing scope
				setAngle?.Invoke( angle );
				setImage?.Invoke( new Lazy<Texture>( gradientTexture ) );
				setSize?.Invoke( "100%" );
				setRepeat?.Invoke( "clamp" );
				return true;
			}

			if ( GetTokenValueUnderParenthesis( p, "radial-gradient", out string radialGradient ) )
			{
				if ( setGradient != null )
				{
					setImage?.Invoke( NoImage );
					setGradient( TryParseRadialGradientInfo( radialGradient, out var radialInfo ) ? radialInfo : default );
					return true;
				}

#pragma warning disable CA2000 // Dispose objects before losing scope
				// Ownership of gradientTexture is transferred to the Lazy<Texture> returned via setImage
				var gradientTexture = GenerateRadialGradientTexture( radialGradient );
#pragma warning restore CA2000 // Dispose objects before losing scope
				setImage?.Invoke( new Lazy<Texture>( gradientTexture ) );
				setSize?.Invoke( "100%" );
				setRepeat?.Invoke( "clamp" );
				return true;
			}

			if ( GetTokenValueUnderParenthesis( p, "conic-gradient", out string conicGradient ) )
			{
				if ( setGradient != null )
				{
					setImage?.Invoke( NoImage );
					setGradient( TryParseConicGradientInfo( conicGradient, out var conicInfo ) ? conicInfo : default );
					return true;
				}

#pragma warning disable CA2000 // Dispose objects before losing scope
				// Ownership of gradientTexture is transferred to the Lazy<Texture> returned via setImage
				var gradientTexture = GenerateConicGradientTexture( conicGradient );
#pragma warning restore CA2000 // Dispose objects before losing scope
				setImage?.Invoke( new Lazy<Texture>( gradientTexture ) );
				setSize?.Invoke( "100%" );
				setRepeat?.Invoke( "clamp" );
				return true;
			}

			if ( GetTokenValueUnderParenthesis( p, "material", out string materialUrl ) )
			{
				return true;
			}

			Log.Warning( $"Unknown Image Type \"{value}\"\n" );

			return false;
		}

		bool SetImageRendering( string value )
		{
			switch ( value )
			{
				case "auto":
				case "anisotropic":
					ImageRendering = UI.ImageRendering.Anisotropic;
					return true;
				case "bilinear":
					ImageRendering = UI.ImageRendering.Bilinear;
					return true;
				case "trilinear":
					ImageRendering = UI.ImageRendering.Trilinear;
					return true;
				case "point":
				case "pixelated":
				case "crisp-edges":
				case "nearest-neighbor":
					ImageRendering = UI.ImageRendering.Point;
					return true;
			}

			Log.Warning( $"Unknown Image Rendering \"{value}\"\n" );

			return false;
		}

		bool SetBackdropFilter( string value )
		{
			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			// 'none' clears any backdrop filters. Reset to the initial (no-op) values rather than null so
			// it also overrides backdrop filters set by a less specific rule.
			if ( p.Is( "none", 0, true ) )
			{
				BackdropFilterBlur = 0;
				BackdropFilterBrightness = 1;
				BackdropFilterContrast = 1;
				BackdropFilterSaturate = 1;
				BackdropFilterSepia = 0;
				BackdropFilterInvert = 0;
				BackdropFilterHueRotate = 0;
				return true;
			}

			while ( !p.IsEnd )
			{
				p = p.SkipWhitespaceAndNewlines();
				if ( p.IsEnd ) return true;

				var name = p.ReadWord( "(" );
				var innervalue = p.ReadInnerBrackets();

				if ( name == "blur" )
				{
					BackdropFilterBlur = Length.Parse( innervalue );
					continue;
				}

				if ( name == "invert" )
				{
					BackdropFilterInvert = Length.Parse( innervalue );
					continue;
				}

				if ( name == "contrast" )
				{
					BackdropFilterContrast = Length.Parse( innervalue );
					continue;
				}

				if ( name == "brightness" )
				{
					BackdropFilterBrightness = Length.Parse( innervalue );
					continue;
				}

				if ( name == "grayscale" )
				{
					BackdropFilterSaturate = Length.Parse( innervalue );

					if ( BackdropFilterSaturate.HasValue )
					{
						var val = BackdropFilterSaturate.Value.GetPixels( 1 );
						BackdropFilterSaturate = 1 - val;
					}

					continue;
				}

				if ( name == "saturate" )
				{
					BackdropFilterSaturate = Length.Parse( innervalue );
					continue;
				}

				if ( name == "sepia" )
				{
					BackdropFilterSepia = Length.Parse( innervalue );
					continue;
				}

				if ( name == "hue-rotate" )
				{
					BackdropFilterHueRotate = Length.Parse( innervalue );
					continue;
				}

				return false;
			}

			return true;
		}

		bool SetFilter( string value )
		{
			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();

			// 'none' clears any filters. Reset to the initial (no-op) values rather than null so it also
			// overrides filters set by a less specific rule.
			if ( p.Is( "none", 0, true ) )
			{
				FilterBlur = 0;
				FilterSaturate = 1;
				FilterSepia = 0;
				FilterBrightness = 1;
				FilterContrast = 1;
				FilterHueRotate = 0;
				FilterInvert = 0;
				FilterTint = Color.White;
				FilterBorderWidth = 0;
				FilterBorderColor = Color.White;
				return true;
			}

			while ( !p.IsEnd )
			{
				p = p.SkipWhitespaceAndNewlines();
				if ( p.IsEnd ) return true;

				var name = p.ReadWord( "(" );
				var innervalue = p.ReadInnerBrackets();

				switch ( name )
				{
					case "blur":
						FilterBlur = Length.Parse( innervalue );
						break;
					case "saturate":
						FilterSaturate = Length.Parse( innervalue );
						break;
					case "greyscale":
					case "grayscale":
						FilterSaturate = Length.Parse( innervalue );

						if ( FilterSaturate.HasValue )
						{
							var val = FilterSaturate.Value.GetPixels( 1 );
							FilterSaturate = 1 - val;
						}
						break;
					case "sepia":
						FilterSepia = Length.Parse( innervalue );
						break;
					case "brightness":
						FilterBrightness = Length.Parse( innervalue );
						break;
					case "contrast":
						FilterContrast = Length.Parse( innervalue );
						break;
					case "hue-rotate":
						FilterHueRotate = Length.Parse( innervalue );
						break;
					case "invert":
						FilterInvert = Length.Parse( innervalue );
						break;
					case "tint":
						FilterTint = Color.Parse( innervalue );
						break;
					case "drop-shadow":
						var shadowList = new ShadowList();
						SetShadow( innervalue, ref shadowList );
						FilterDropShadow = shadowList;
						break;
					case "border-wrap":
						SetFilterBorderWrap( innervalue );
						break;
					default:
						Log.Warning( $"Unknown filter property {innervalue}" );
						return false;
				}

			}

			return true;
		}

		bool SetMaskImageFromTexture( Lazy<Texture> texture )
		{
			if ( texture == null )
				return true;

			OnPropertySet( "mask-image" );
			_maskImage = texture;

			return true;
		}

		bool SetMaskMode( string value )
		{
			switch ( value )
			{
				case "match-source":
					MaskMode = UI.MaskMode.MatchSource;
					return true;
				case "alpha":
					MaskMode = UI.MaskMode.Alpha;
					return true;
				case "luminance":
					MaskMode = UI.MaskMode.Luminance;
					return true;
				default:
					Log.Warning( $"Unhandled mask-mode property: {value}" );
					return false;
			}
		}

		bool SetBackgroundGradient( GradientInfo gradient )
		{
			OnPropertySet( "background-gradient" );
			BackgroundGradient = gradient;
			return true;
		}

		bool SetBackgroundImageFromTexture( Lazy<Texture> texture )
		{
			if ( texture == null )
				return true;

			OnPropertySet( "background-image" );
			_backgroundImage = texture;
			Dirty();

			return true;
		}

		bool SetBackgroundAngle( float value )
		{
			if ( value < 0 )
				return false;

			BackgroundAngle = value;
			return true;
		}

		bool SetMaskAngle( float value )
		{
			if ( value < 0 )
				return false;

			MaskAngle = value;
			return true;
		}

		/// <summary>
		/// A gradient angle, converted from CSS to the convention both gradient paths use.
		/// CSS measures clockwise from "to top", we measure clockwise from "to bottom", so
		/// the two are mirrored: 0deg (up) becomes 180, 180deg (down) becomes 0, and 90deg
		/// (right) stays put. Result is radians, wrapped to [0, 2pi) - the background-angle
		/// style the baked path writes through rejects negatives.
		/// </summary>
		bool TryParseAngle( string value, out float outAngle )
		{
			outAngle = 0.0f;

			var angle = GetAngleInDegrees( value );

			if ( !angle.HasValue ) return false;

			var degrees = (180f - angle.Value.Value).UnsignedMod( 360f );

			outAngle = degrees.DegreeToRadian();

			return true;
		}

		bool SetBackgroundSize( string value )
		{
			var p = new Parse( value );
			if ( p.TryReadLength( out var lenx ) )
			{
				BackgroundSizeX = lenx;
				BackgroundSizeY = lenx;

				if ( p.TryReadLength( out var leny ) )
				{
					BackgroundSizeY = leny;
				}
			}

			return true;
		}

		bool SetMaskPosition( string value )
		{
			var p = new Parse( value );
			if ( p.TryReadLength( out var lenx ) )
			{
				MaskPositionX = lenx;
				MaskPositionY = lenx;

				if ( p.TryReadLength( out var leny ) )
				{
					MaskPositionY = leny;
				}
			}

			return true;
		}

		bool SetMaskSize( string value )
		{
			var p = new Parse( value );
			if ( p.TryReadLength( out var lenx ) )
			{
				MaskSizeX = lenx;
				MaskSizeY = lenx;

				if ( p.TryReadLength( out var leny ) )
				{
					MaskSizeY = leny;
				}
			}

			return true;
		}

		bool SetBackgroundPosition( string value )
		{
			var p = new Parse( value );
			if ( p.TryReadLength( out var lenx ) )
			{
				BackgroundPositionX = lenx;
				BackgroundPositionY = lenx;

				if ( p.TryReadLength( out var leny ) )
				{
					BackgroundPositionY = leny;
				}
			}

			return true;
		}

		bool SetMaskScope( string value )
		{
			switch ( value )
			{
				case "default":
					MaskScope = Sandbox.UI.MaskScope.Default;
					return true;

				case "filter":
					MaskScope = Sandbox.UI.MaskScope.Filter;
					return true;
			}

			return false;
		}

		bool SetMaskRepeat( string value )
		{
			switch ( value )
			{
				case "no-repeat":
					MaskRepeat = Sandbox.UI.BackgroundRepeat.NoRepeat;
					return true;

				case "repeat-x":
					MaskRepeat = Sandbox.UI.BackgroundRepeat.RepeatX;
					return true;

				case "repeat-y":
					MaskRepeat = Sandbox.UI.BackgroundRepeat.RepeatY;
					return true;

				case "repeat":
					MaskRepeat = Sandbox.UI.BackgroundRepeat.Repeat;
					return true;

				case "round":
				case "clamp":
					MaskRepeat = Sandbox.UI.BackgroundRepeat.Clamp;
					return true;
			}

			return false;
		}

		bool SetBackgroundClip( string value )
		{
			if ( !Enum.TryParse<BackgroundClip>( value.Replace( "-", "" ), true, out var clip ) )
				return false;

			BackgroundClip = clip;
			return true;
		}

		bool SetBackgroundRepeat( string value )
		{
			switch ( value )
			{
				case "no-repeat":
					BackgroundRepeat = Sandbox.UI.BackgroundRepeat.NoRepeat;
					return true;

				case "repeat-x":
					BackgroundRepeat = Sandbox.UI.BackgroundRepeat.RepeatX;
					return true;

				case "repeat-y":
					BackgroundRepeat = Sandbox.UI.BackgroundRepeat.RepeatY;
					return true;

				case "repeat":
					BackgroundRepeat = Sandbox.UI.BackgroundRepeat.Repeat;
					return true;

				case "round":
				case "clamp":
					BackgroundRepeat = Sandbox.UI.BackgroundRepeat.Clamp;
					return true;
			}

			return false;
		}

		bool SetTextGradientLinear( string gradient )
		{
			OnPropertySet( "text-gradient" );
			TextGradient = new();
			TextGradient.GradientType = GradientInfo.GradientTypes.Linear;

			// CSS degrees, and an omitted angle means "to bottom".
			TextGradient.Angle = 180f;

			var p = new Parse( gradient );
			p.SkipWhitespaceAndNewlines();

			var restoreP = p;

			if ( !p.TryReadColor( out var _ ) )
			{
				p = restoreP;

				var angle = p.ReadUntilOrEnd( ",", true );
				p.SkipWhitespaceAndNewlines( "," );

				if ( !string.IsNullOrEmpty( angle ) )
				{
					SetTextGradientAngle( angle );
				}
			}
			else
			{
				p = restoreP;
			}

			var colors = p.ReadRemaining();
			var gradientData = ParseGradient( colors );

			TextGradient.ColorOffsets = ImmutableArray.Create<GradientColorOffset>();
			foreach ( var gen in gradientData )
			{
				TextGradient.ColorOffsets = TextGradient.ColorOffsets.Add( gen.from );
				TextGradient.ColorOffsets = TextGradient.ColorOffsets.Add( gen.to );
			}

			return true;
		}

		bool SetTextGradientRadial( string gradient )
		{
			OnPropertySet( "text-gradient" );
			TextGradient = new();
			TextGradient.OffsetX = Length.Percent( 50 ).Value;
			TextGradient.OffsetY = Length.Percent( 50 ).Value;
			TextGradient.GradientType = GradientInfo.GradientTypes.Radial;
			TextGradient.SizeMode = GradientInfo.RadialSizeMode.FarthestSide;

			var p = new Parse( gradient );
			p.SkipWhitespaceAndNewlines();

			var restoreP = p;

			if ( !p.TryReadColor( out var _ ) )
			{
				p = restoreP;

				var sizemode = p.ReadUntilOrEnd( ", ", true );
				p.SkipWhitespaceAndNewlines();
				var position = p.ReadUntilOrEnd( ",", true );
				p.SkipWhitespaceAndNewlines( "," );

				if ( !string.IsNullOrEmpty( sizemode ) )
				{
					SetTextGradientSizeMode( sizemode );
				}

				if ( !string.IsNullOrEmpty( position ) )
				{
					SetTextGradientPosition( position );
				}
			}
			else
			{
				p = restoreP;
			}

			var colors = p.ReadRemaining();
			var gradientData = ParseGradient( colors );

			TextGradient.ColorOffsets = ImmutableArray.Create<GradientColorOffset>();
			foreach ( var gen in gradientData )
			{
				TextGradient.ColorOffsets = TextGradient.ColorOffsets.Add( gen.from );
				TextGradient.ColorOffsets = TextGradient.ColorOffsets.Add( gen.to );
			}

			return true;
		}

		bool SetTextGradientPosition( string value )
		{
			var p = new Parse( value );

			if ( p.Is( "at " ) )
				p.Pointer += 3;

			if ( p.TryReadLength( out var lenx ) )
			{
				OnPropertySet( "text-gradient" );
				TextGradient.OffsetX = lenx;
				TextGradient.OffsetY = lenx;

				if ( p.TryReadLength( out var leny ) )
				{
					TextGradient.OffsetY = leny;
				}
				return true;
			}

			return false;
		}

		bool SetTextGradientSizeMode( string value )
		{
			switch ( value )
			{
				case "circle":
					OnPropertySet( "text-gradient" );
					TextGradient.SizeMode = GradientInfo.RadialSizeMode.Circle;
					return true;
				case "closest-corner":
					OnPropertySet( "text-gradient" );
					TextGradient.SizeMode = GradientInfo.RadialSizeMode.ClosestCorner;
					return true;
				case "closest-side":
					OnPropertySet( "text-gradient" );
					TextGradient.SizeMode = GradientInfo.RadialSizeMode.ClosestSide;
					return true;
				case "farthest-corner":
					OnPropertySet( "text-gradient" );
					TextGradient.SizeMode = GradientInfo.RadialSizeMode.FarthestCorner;
					return true;
				case "farthest-side":
					OnPropertySet( "text-gradient" );
					TextGradient.SizeMode = GradientInfo.RadialSizeMode.FarthestSide;
					return true;
			}

			return false;
		}

		bool SetTextGradientAngle( string value )
		{
			var angle = GetAngleInDegrees( value );

			if ( !angle.HasValue ) return false;

			var angler = angle.Value;
			OnPropertySet( "text-gradient" );
			TextGradient.Angle = angler.Value;

			return true;
		}

		bool SetFontSmooth( string value )
		{
			value = value.Trim();

			// CSS 'none' means no smoothing.
			if ( value.Equals( "none", System.StringComparison.OrdinalIgnoreCase ) )
			{
				FontSmooth = UI.FontSmooth.Never;
				return true;
			}

			if ( Enum.TryParse<FontSmooth>( value, true, out var fontSmooth ) )
			{
				FontSmooth = fontSmooth;
				return true;
			}

			return false;
		}

		/// <summary>
		/// Sets one axis of a logical box property (e.g. margin-block) from one or two lengths.
		/// </summary>
		bool SetAxis( string value, Action<Length> setStart, Action<Length> setEnd )
		{
			var p = new Parse( value );
			p = p.SkipWhitespaceAndNewlines();
			if ( p.IsEnd ) return false;

			if ( !p.TryReadLength( out var start ) ) return false;

			p = p.SkipWhitespaceAndNewlines();
			if ( p.TryReadLength( out var end ) )
			{
				setStart( start );
				setEnd( end );
			}
			else
			{
				setStart( start );
				setEnd( start );
			}

			return true;
		}

		/// <summary>
		/// Sets font-size, also accepting the CSS absolute-size keywords (xx-small .. xxx-large).
		/// </summary>
		bool SetFontSize( string value )
		{
			int? px = value.Trim().ToLowerInvariant() switch
			{
				"xx-small" => 10,
				"x-small" => 12,
				"small" => 14,
				"medium" => 16,
				"large" => 18,
				"x-large" => 24,
				"xx-large" => 32,
				"xxx-large" => 48,
				_ => null
			};

			if ( px.HasValue )
			{
				FontSize = Length.Pixels( px.Value );
				return true;
			}

			FontSize = Length.Parse( value );
			return FontSize.HasValue;
		}

		/// <summary>
		/// Sets letter-spacing, accepting 'normal' (no extra spacing) as well as lengths.
		/// </summary>
		bool SetLetterSpacing( string value )
		{
			if ( value.Trim().Equals( "normal", System.StringComparison.OrdinalIgnoreCase ) )
			{
				LetterSpacing = Length.Pixels( 0 );
				return true;
			}

			LetterSpacing = Length.Parse( value );
			return LetterSpacing.HasValue;
		}

		/// <summary>
		/// Sets word-spacing, accepting 'normal' (no extra spacing) as well as lengths.
		/// </summary>
		bool SetWordSpacing( string value )
		{
			if ( value.Trim().Equals( "normal", System.StringComparison.OrdinalIgnoreCase ) )
			{
				WordSpacing = Length.Pixels( 0 );
				return true;
			}

			WordSpacing = Length.Parse( value );
			return WordSpacing.HasValue;
		}

		/// <summary>
		/// Sets flex-flow, the shorthand for flex-direction and flex-wrap (either or both, any order).
		/// </summary>
		bool SetFlexFlow( string value )
		{
			bool any = false;

			foreach ( var token in value.Split( new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries ) )
			{
				var word = token.ToLowerInvariant();

				if ( word is "row" or "row-reverse" or "column" or "column-reverse" )
					any |= SetFlexDirction( word );
				else if ( word is "nowrap" or "wrap" or "wrap-reverse" )
					any |= SetFlexWrap( word );
			}

			return any;
		}

		/// <summary>
		/// Whether a token in the 'font' shorthand is the font-size (a size keyword, a length, or a
		/// size/line-height pair) rather than a weight/style keyword or bare weight number.
		/// </summary>
		static bool IsFontSizeToken( string token )
		{
			switch ( token.ToLowerInvariant() )
			{
				case "xx-small":
				case "x-small":
				case "small":
				case "medium":
				case "large":
				case "x-large":
				case "xx-large":
				case "xxx-large":
					return true;
			}

			if ( token.Contains( '/' ) ) return true;

			// A length such as 16px / 1.5em / 100% has both a digit and a unit; a bare weight number doesn't.
			bool hasDigit = false, hasUnit = false;
			foreach ( var c in token )
			{
				if ( char.IsDigit( c ) ) hasDigit = true;
				else if ( c != '.' && c != '-' && c != '+' ) hasUnit = true;
			}

			return hasDigit && hasUnit;
		}

		/// <summary>
		/// Sets the 'font' shorthand: [ style | variant | weight ]* size[/line-height] family. Dispatches
		/// to the individual longhands; the font-size is required.
		/// </summary>
		bool SetFont( string value )
		{
			var tokens = value.Split( new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries );
			if ( tokens.Length == 0 ) return false;

			int sizeIndex = -1;
			for ( int i = 0; i < tokens.Length; i++ )
			{
				if ( IsFontSizeToken( tokens[i] ) )
				{
					sizeIndex = i;
					break;
				}
			}

			// font-size (and therefore a family after it) is required for the shorthand to be valid.
			if ( sizeIndex < 0 || sizeIndex + 1 >= tokens.Length )
				return false;

			// Style / variant / weight before the size.
			for ( int i = 0; i < sizeIndex; i++ )
			{
				var token = tokens[i].ToLowerInvariant();

				if ( token is "italic" or "oblique" )
					Set( "font-style", token );
				else if ( token is "normal" or "small-caps" )
					continue; // variant/style we don't track separately
				else
					Set( "font-weight", token );
			}

			// Size, optionally with a line-height after a slash.
			var sizePart = tokens[sizeIndex];
			var slash = sizePart.IndexOf( '/' );
			if ( slash >= 0 )
			{
				Set( "font-size", sizePart.Substring( 0, slash ) );
				Set( "line-height", sizePart.Substring( slash + 1 ) );
			}
			else
			{
				Set( "font-size", sizePart );
			}

			FontVariationSettings = default( UI.FontVariationSettings );
			FontOpticalSizing = UI.FontOpticalSizing.Auto;

			// Everything after the size is the font-family.
			Set( "font-family", string.Join( " ", tokens, sizeIndex + 1, tokens.Length - sizeIndex - 1 ) );

			return true;
		}

		bool SetObjectFit( string value )
		{
			value = value.Trim();

			// We have no never-upscale mode, so scale-down maps to the closest equivalent, contain.
			if ( value == "scale-down" )
			{
				ObjectFit = UI.ObjectFit.Contain;
				return true;
			}

			if ( Enum.TryParse<ObjectFit>( value, true, out var objectFit ) )
			{
				ObjectFit = objectFit;
				return true;
			}

			return false;
		}

		bool SetOutline( string value )
		{
			// Same behaviour as border, minus a line style to set
			return SetBorder( value, v => OutlineWidth = v, c => OutlineColor = c, _ => { } );
		}

		Length? GetAngleInDegrees( string value )
		{
			var p = new Parse( value );

			p.SkipWhitespaceAndNewlines();

			//
			// https://www.w3.org/TR/css-images-3/#linear-gradient-syntax
			// Straight CSS degrees - clockwise from "to top". Callers convert to whatever
			// their own renderer wants.
			//
			Dictionary<string, float> directions = new Dictionary<string, float>()
			{
				{ "top", 0 },
				{ "right", 90 },
				{ "bottom", 180 },
				{ "left", 270 }
			};

			Length? result = null;
			if ( p.Is( "to ", 0, true ) )
			{
				p.Pointer += 3;
				p.SkipWhitespaceAndNewlines();

				foreach ( var (name, angle) in directions )
				{
					if ( p.Is( name, 0, true ) )
						return angle;
				}
			}

			var lastP = p;

			// We only want to fetch specific units from here, otherwise we'll fallback to parsing other units
			if ( result == null && p.TryReadLength( out var lenx ) )
			{
				// If it's pixels, lets check the other units
				if ( lenx.Unit != LengthUnit.Pixels )
					return lenx;
			}

			// Still not found
			if ( result == null )
			{
				// Reset our pointer and try and parse with units
				p = lastP;
				if ( p.TryReadFloat( out var num ) )
				{
					var unit = "deg";
					if ( p.IsLetter ) unit = p.ReadUntilWhitespaceOrNewlineOrEnd( "," );

					return StyleHelpers.RotationDegrees( num, unit );
				}
			}

			return null;
		}

	}
}
