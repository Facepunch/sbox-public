using Sandbox.UI;
using System;

namespace Editor;

public partial class Widget
{
	// What draws it, while its window has one
	WidgetPanel _panel;

	/// <summary>
	/// The panel that draws this widget. Null until its window has been opened with the widget visible in it.
	/// </summary>
	internal WidgetPanel DrawnBy => _panel;

	bool _ranBasePaint;

	/// <summary>
	/// Redraw this widget and the ones in it before the next frame, because what it looks like changed
	/// </summary>
	public virtual void Update()
	{
		if ( !IsValid || !UpdatesEnabled ) return;
		RedrawTree();
	}

	void RedrawTree()
	{
		_panel?.Repaint();

		foreach ( var child in _children )
		{
			if ( !child.IsWindow && child._updatesEnabled ) child.RedrawTree();
		}
	}

	/// <summary>
	/// Redraw this widget and everything in it.
	/// </summary>
	internal void UpdateTree()
	{
		Update();

		foreach ( var child in _children )
			child.UpdateTree();
	}

	/// <summary>
	/// Turn off to keep what's on screen as it is while this widget changes. It's redrawn when it's turned back on.
	/// </summary>
	public bool UpdatesEnabled
	{
		get => _updatesEnabled && (IsWindow || _parent is null || _parent.UpdatesEnabled);
		set
		{
			if ( _updatesEnabled == value ) return;
			_updatesEnabled = value;
			if ( value ) UpdateTree();
		}
	}

	bool _updatesEnabled = true;

	/// <summary>
	/// Draw everything this widget is, under its children.
	/// </summary>
	internal void Draw( Painter painter, Rect rect )
	{
		DrawBackground( painter, rect );
		DrawContents( painter, rect, _panel.ScaleToScreen );

		_ranBasePaint = false;

		using var paint = Paint.Begin( painter, this );
		if ( IsField ) DrawFieldLine();
		if ( Guard.Run( this, static x => x.OnPaintOverride?.Invoke() ?? false ) ) return;

		Guard.Run( this, static x => x.OnPaint() );
		if ( _ranBasePaint ) PaintBase();
	}

	/// <summary>
	/// Draw what this type of widget has over its background. The rectangle is in pixels, and a unit is as many as the scale.
	/// </summary>
	private protected virtual void DrawContents( Painter painter, Rect rect, float scale ) { }

	/// <summary>
	/// It's somewhere to type, so it has a line around it that shows when it's being typed in.
	/// </summary>
	private protected virtual bool IsField => false;

	/// <summary>
	/// One with no background is part of something else, which has a line of its own. One with a border has been given a line.
	/// </summary>
	void DrawFieldLine()
	{
		var style = ComputedStyle;
		if ( style.BackgroundColor is not { a: > 0 } || style.BorderWidth is not { Left: <= 0, Top: <= 0, Right: <= 0, Bottom: <= 0 } ) return;

		var margin = style.Margin;
		Theme.DrawFieldLine( LocalRect.Shrink( margin.Left, margin.Top, margin.Right, margin.Bottom ), IsFocused, Enabled, style.BorderRadius.Left );
		Paint.ClearPen();
	}

	void DrawBackground( Painter painter, Rect rect )
	{
		using var _ = painter.Scope();

		if ( IsWindow && !NoSystemBackground && !TranslucentBackground )
		{
			painter.Fill = Theme.WindowBackground;
			painter.Rect( rect );
		}

		ComputedStyle.DrawBox( painter, rect, _panel.ScaleToScreen );
	}

	/// <summary>
	/// Override the widget's paint process.
	///
	/// Return <see langword="true"/> to prevent the default paint action, which is to call <see cref="OnPaint"/>.
	/// </summary>
	public Func<bool> OnPaintOverride;

	/// <summary>
	/// Override to custom paint your widget, for example using <see cref="Paint"/>. Can be overwritten by <see cref="OnPaintOverride" />.
	/// </summary>
	protected virtual void OnPaint()
	{
		_ranBasePaint = true;
	}

	/// <summary>
	/// Catch up with changes to what it draws, before the next frame. Asked for with <see cref="PostedEvents.Refresh"/>.
	/// </summary>
	internal virtual void RunRefresh() { }

	/// <summary>
	/// What this kind of widget looks like by itself, if <see cref="OnPaint"/> was left to it.
	/// </summary>
	private protected virtual void PaintBase()
	{

	}

	int _contentHash = -1234;
	RealTimeSince timeSinceUpdate = 10;

	/// <summary>
	/// Whether <see cref="SetContentHash(Func{int}, float)"/> would look at the hash now.
	/// </summary>
	internal bool ContentHashDue( float secondsDebounce ) => timeSinceUpdate >= secondsDebounce;

	/// <summary>
	/// Call every frame/tick to redraw this Widget on content change
	/// </summary>
	public bool SetContentHash( int hash, float secondsDebounce = 0.1f )
	{
		if ( timeSinceUpdate < secondsDebounce )
			return false;

		timeSinceUpdate = 0;

		if ( _contentHash == hash ) return false;

		_contentHash = hash;
		Update();
		return true;
	}

	/// <summary>
	/// Call every frame/tick to redraw this Widget on content change
	/// </summary>
	public bool SetContentHash( Func<int> getHash, float secondsDebounce = 0.1f )
	{
		if ( timeSinceUpdate < secondsDebounce )
			return false;

		return SetContentHash( getHash(), 0 );
	}

	/// <summary>
	/// Give it a native window of its own. Widgets are drawn together, so nothing needs one: this makes no difference.
	/// </summary>
	public bool NativeWindow { get; set; }

	/// <summary>
	/// Don't fill the window behind this widget, if it is one.
	/// </summary>
	public bool TranslucentBackground
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	/// <summary>
	/// This widget covers itself completely, so don't fill the window behind it.
	/// </summary>
	public bool NoSystemBackground
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	/// <summary>
	/// Fade this widget and everything in it, from 0 to 1.
	/// </summary>
	public void SetEffectOpacity( float f )
	{
		_effectOpacity = Math.Clamp( f, 0, 1 );
		if ( _panel is not null ) _panel.Style.Opacity = _effectOpacity;
	}

	float _effectOpacity = 1;

	/// <summary>
	/// Whether dragging this moves the window, as a title bar does. Null leaves it to what it's in.
	/// </summary>
	internal bool? DragsWindow
	{
		get;
		set
		{
			field = value;
			SyncWindowDrag();
		}
	}

	void SyncWindowDrag()
	{
		if ( _panel is null ) return;
		_panel.SetClass( "window-drag", DragsWindow == true );
		_panel.SetClass( "window-nodrag", DragsWindow == false );
	}

	//
	// Cursor
	//

	CursorShape _cursor = CursorShape.None;
	Pixmap _pixmapCursor;

	/// <summary>
	/// Cursor override for this widget.
	/// </summary>
	public virtual CursorShape Cursor
	{
		get => _cursor;
		set
		{
			_cursor = value;
			_pixmapCursor = null;
		}
	}

	/// <summary>
	/// Custom cursor override for this widget.
	/// Will override <see cref="Cursor"/> with <see cref="CursorShape.CustomCursor"/>.
	/// </summary>
	public virtual Pixmap PixmapCursor
	{
		get => _pixmapCursor;
		set
		{
			_pixmapCursor = value;
			_cursor = value is null ? CursorShape.None : CursorShape.CustomCursor;
		}
	}

	/// <summary>
	/// The cursor this widget has where the mouse is now, or none.
	/// </summary>
	private protected virtual CursorShape OwnCursor => _cursor;

	/// <summary>
	/// The cursor over this widget: its own, or the one for what it's in. With an image if it's a custom one.
	/// </summary>
	internal CursorShape GetEffectiveCursor( out Pixmap image )
	{
		for ( var widget = this; widget is not null; widget = widget._parent )
		{
			if ( widget.OwnCursor is var cursor && cursor != CursorShape.None )
			{
				image = cursor == CursorShape.CustomCursor ? widget._pixmapCursor : null;
				return cursor;
			}

			if ( widget.IsWindow ) break;
		}

		image = null;
		return CursorShape.Arrow;
	}

	//
	// Panel
	//

	/// <summary>
	/// Start being drawn in a panel. Hidden children wait until they're shown.
	/// </summary>
	internal void AttachPanel( Panel parent )
	{
		if ( _panel is null )
		{
			_panel = CreatePanel();
			if ( _effectOpacity < 1 ) _panel.Style.Opacity = _effectOpacity;
			SyncWindowDrag();
		}

		_panel.Parent = parent;
		SyncPanelRect( true );
		SyncPanelPointer();
		_panel.SetShown( true );

		foreach ( var child in _children )
		{
			if ( child is { _visible: true, IsWindow: false, _panel: null } ) child.AttachPanel( _panel );
		}

		OrderPanels();
	}

	private protected virtual WidgetPanel CreatePanel() => new( this );

	/// <summary>
	/// Stop being drawn, along with everything in it.
	/// </summary>
	internal void DetachPanel()
	{
		if ( _panel is null ) return;

		foreach ( var child in _children )
		{
			if ( !child.IsWindow ) child.DetachPanel();
		}

		var panel = _panel;
		_panel = null;
		OnPanelDetached( panel );
		panel.Delete( true );
	}

	private protected virtual void OnPanelDetached( WidgetPanel panel ) { }

	void SyncPanelVisible()
	{
		if ( IsWindow ) return;

		if ( _panel is not null )
		{
			_panel.SetShown( _visible );
			return;
		}

		if ( _visible && _parent?._panel is { } parent )
		{
			AttachPanel( parent );
			_parent.OrderPanels();
		}
	}

	void SyncPanelRect( bool resized )
	{
		if ( _panel is null ) return;

		// A window's is the window's
		_panel.SetRect( IsWindow ? _rect with { X = 0, Y = 0 } : _rect );
		_panel.SetPlacement( Placement );
		if ( resized ) _panel.Repaint();
	}

	void SyncPanelPointer() => _panel?.SetTakesPointer( !TransparentForMouseEvents );

	/// <summary>
	/// Draw the children in their order, back to front.
	/// </summary>
	void OrderPanels()
	{
		if ( _panel is null ) return;

		var index = 0;
		foreach ( var child in _children )
		{
			if ( child._panel is not { } panel || panel.Parent != _panel ) continue;
			if ( panel.SiblingIndex != index ) _panel.SetChildIndex( panel, index );
			index++;
		}
	}
}
