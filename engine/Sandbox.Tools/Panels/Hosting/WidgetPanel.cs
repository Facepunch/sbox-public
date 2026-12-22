using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// Draws a widget. The widget decides where everything is, so this has no layout of its own.
/// </summary>
internal class WidgetPanel : Panel
{
	readonly Widget _widget;

	LayoutRect _rect = new( int.MinValue, 0, 0, 0 );
	int _version;
	bool? _shown;
	bool? _takesPointer;

	public WidgetPanel( Widget widget )
	{
		_widget = widget;

		Style.Position = PositionMode.Absolute;
		Style.Overflow = OverflowMode.Hidden;
	}

	public Widget Widget => _widget;

	/// <summary>
	/// Draw it again. Nothing else makes it, so a widget that doesn't change costs nothing.
	/// </summary>
	public void Repaint()
	{
		_version++;
		MarkPaintChanged();
	}

	public void SetRect( LayoutRect rect )
	{
		if ( _rect == rect ) return;

		if ( _rect.X != rect.X ) Style.Left = rect.X;
		if ( _rect.Y != rect.Y ) Style.Top = rect.Y;
		if ( _rect.Width != rect.Width ) Style.Width = rect.Width;
		if ( _rect.Height != rect.Height ) Style.Height = rect.Height;
		_rect = rect;
	}

	System.Numerics.Matrix3x2? _placement;

	/// <summary>
	/// Draw it through a transform to its parent, instead of where its rectangle is.
	/// </summary>
	public void SetPlacement( System.Numerics.Matrix3x2? placement )
	{
		if ( placement is null && _placement is null ) return;
		_placement = placement;

		if ( placement is not { } m )
		{
			Style.Transform = null;
			Style.Left = _rect.X;
			Style.Top = _rect.Y;
			return;
		}

		Style.Left = m.M31;
		Style.Top = m.M32;

		m.Translation = default;
		var transform = new PanelTransform();
		transform.AddMatrix3D( new System.Numerics.Matrix4x4( m ) );
		Style.Transform = transform;
		Style.TransformOriginX = 0;
		Style.TransformOriginY = 0;
	}

	public void SetShown( bool shown )
	{
		if ( _shown == shown ) return;
		_shown = shown;
		Style.Display = shown ? DisplayMode.Flex : DisplayMode.None;
	}

	public void SetTakesPointer( bool takes )
	{
		if ( _takesPointer == takes ) return;
		_takesPointer = takes;
		Style.PointerEvents = takes ? PointerEvents.All : PointerEvents.None;
	}

	public override void OnDraw( Painter painter )
	{
		if ( _widget.IsValid ) _widget.Draw( painter, new Rect( 0, Box.Rect.Size ) );
	}

	internal override bool TryGetDrawKey( out DrawKey key )
	{
		key = new DrawKey( this, _version, Box.Rect, default );
		return true;
	}

	internal override bool DrawKeyHolds( in DrawKey drawn ) => drawn.Version == _version && drawn.Source == this && drawn.Rect == Box.Rect;

	public override bool HasTooltip => _widget.IsValid && WidgetInput.HasMouse( _widget.GetWindow() ) && !string.IsNullOrWhiteSpace( _widget.ShownToolTip );

	/// <summary>
	/// The mouse went to another part of the widget, which is like it going to another widget.
	/// </summary>
	public void RestartTooltip() => UISystem?.Tooltips.Clear();

	protected override Panel CreateTooltipPanel()
	{
		// Asked for as it's shown: a widget may well only have its text when somebody wants it
		Tooltip = BreakParagraphs( _widget.ShownToolTip );
		var panel = base.CreateTooltipPanel();

		if ( panel is null ) return null;

		panel.Style.MaxWidth = 640;
		panel.Style.Set( "padding: 5px 8px;" );
		panel.Style.BorderWidth = 1;
		panel.Style.BorderColor = Theme.BorderLight;
		panel.Style.Set( "border-radius", "0" );
		panel.Style.BackgroundColor = Theme.WidgetBackground;
		panel.Style.FontColor = Theme.TextControl;
		panel.Style.FontFamily = Theme.DefaultFont;
		panel.Style.FontSize = 11;
		panel.Style.FontWeight = 400;

		// Tooltips can have simple HTML in them
		if ( IsHtml( Tooltip ) && panel.Children.FirstOrDefault() is Sandbox.UI.Label label )
		{
			panel.StyleSheet.Parse( "b { font-weight: 700; } i { font-style: italic; }" );
			label.IsRich = true;
		}
		else
		{
			// The line breaks in plain text are meant
			panel.Style.WhiteSpace = WhiteSpace.PreWrap;
		}

		return panel;
	}

	/// <summary>
	/// Rich labels don't put paragraphs on their own lines, so have line breaks between them instead.
	/// </summary>
	static string BreakParagraphs( string html )
	{
		if ( html is null || !html.Contains( "<p>" ) ) return html;

		var parts = html.Replace( "</p>", "" ).Split( "<p>", StringSplitOptions.RemoveEmptyEntries );
		return string.Join( "<br>", parts );
	}

	/// <summary>
	/// Whether text has a tag in it, rather than just something that's less than something else.
	/// </summary>
	static bool IsHtml( string text )
	{
		for ( var i = text.IndexOf( '<' ); i >= 0 && i + 1 < text.Length; i = text.IndexOf( '<', i + 1 ) )
		{
			if ( (char.IsAsciiLetter( text[i + 1] ) || text[i + 1] == '/') && text.IndexOf( '>', i ) > 0 ) return true;
		}

		return false;
	}
}
