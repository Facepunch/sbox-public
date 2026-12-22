using System;
using Feature = Editor.DockManager.DockWidgetFeature;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// Where docks being dragged would go.
/// </summary>
/// <param name="Container">The docks they'd join.</param>
/// <param name="Side">Which side they'd be on. Center is as tabs, if there's an area.</param>
/// <param name="Area">The area they'd be beside or in, or null for an edge of the container.</param>
/// <param name="TabIndex">Which place their tabs would have, or -1 for the end.</param>
internal readonly record struct DockPlace( DockContainer Container, Side Side, DockAreaWidget Area = null, int TabIndex = -1 );

/// <summary>
/// Over a container while docks are dragged across it: buttons for the places they can go, and the one they'd have if
/// they were dropped now.
/// </summary>
internal sealed class DockDropOverlay : Widget
{
	/// <summary>
	/// How much of a container docks dropped at its edge get.
	/// </summary>
	public const float EdgeFraction = 1.0f / 3;

	const int ButtonSize = 40;
	const int EdgeMargin = 4;

	// This near the edge is for pinning, shown as a strip this wide
	const int PinZone = 8;
	const int PinPreview = 32;

	readonly record struct Button( Rect Rect, DockPlace Target );

	static readonly Side[] _sides = [Side.TopDockWidgetArea, Side.RightDockWidgetArea, Side.BottomDockWidgetArea, Side.LeftDockWidgetArea];

	readonly DockContainer _container;
	readonly List<Button> _buttons = new();

	DockAreaWidget _area;
	DockPlace? _target;

	public DockDropOverlay( DockContainer container ) : base( container )
	{
		_container = container;
		TransparentForMouseEvents = true;
		Visible = false;
	}

	public static Color BorderColor => Theme.Focus;

	/// <summary>
	/// The mouse is over the container with docks. Returns where they'd go, or null if that's nowhere here.
	/// </summary>
	public DockPlace? Track( DockDrag drag, Vector2 screenPosition )
	{
		var area = _container.AreaAt( screenPosition );
		var target = Update( drag, area, screenPosition );

		if ( Hidden )
		{
			Raise();
			Visible = true;
		}
		else if ( area == _area && target == _target )
		{
			return target;
		}

		_area = area;
		_target = target;
		Update();
		return target;
	}

	public void Stop()
	{
		_area = null;
		_target = null;
		Visible = false;
	}

	DockPlace? Update( DockDrag drag, DockAreaWidget area, Vector2 screenPosition )
	{
		var only = _container.OnlyArea;
		var empty = only is null && !_container.OpenAreas.Any();
		var whole = drag.WholeArea;
		var position = FromScreen( screenPosition );

		_buttons.Clear();

		// There's nowhere around the only area for all of it to go
		if ( only is null || only != whole )
		{
			foreach ( var side in _sides ) AddEdge( side );
			if ( empty || only is not null ) AddCenter( LocalRect.Center, only );
		}

		if ( area is not null && area != whole && only is null )
		{
			var center = LocalRectOf( area ).Center;
			AddCenter( center, area );
			foreach ( var side in _sides ) Add( center + Direction( side ) * ButtonSize, new DockPlace( _container, side, area ) );
		}

		if ( drag.Has( Feature.Pinnable ) && PinSideAt( position ) is { } pin ) return new DockPlace( _container, pin );

		// The last added are on top
		for ( var i = _buttons.Count - 1; i >= 0; i-- )
		{
			if ( _buttons[i].Rect.IsInside( position ) ) return _buttons[i].Target;
		}

		// On the tabs, next to the one that's there
		if ( area is not null && area != whole && !area.TitleBar.Hidden && area.TitleBar.ScreenRect.IsInside( screenPosition ) )
			return new DockPlace( _container, Side.CenterDockWidgetArea, area, area.TitleBar.IndexAt( screenPosition ) );

		return null;
	}

	Rect LocalRectOf( Widget widget ) => new( FromScreen( widget.ScreenPosition ), widget.Size );

	void Add( Vector2 center, DockPlace target ) => _buttons.Add( new Button( new Rect( center - ButtonSize * 0.5f, ButtonSize ), target ) );
	void AddCenter( Vector2 center, DockAreaWidget area ) => Add( center, new DockPlace( _container, Side.CenterDockWidgetArea, area ) );

	void AddEdge( Side side )
	{
		var direction = Direction( side );
		Add( LocalRect.Center + direction * (LocalRect.Size * 0.5f - EdgeMargin - ButtonSize * 0.5f), new DockPlace( _container, side ) );
	}

	static Vector2 Direction( Side side ) => side.ToUnpinned() switch
	{
		Side.LeftDockWidgetArea => new Vector2( -1, 0 ),
		Side.RightDockWidgetArea => new Vector2( 1, 0 ),
		Side.TopDockWidgetArea => new Vector2( 0, -1 ),
		Side.BottomDockWidgetArea => new Vector2( 0, 1 ),
		_ => default
	};

	/// <summary>
	/// The side to pin to at a position: on the tabs of the docks already pinned there, or right at the edge.
	/// </summary>
	Side? PinSideAt( Vector2 position )
	{
		foreach ( var side in DockSides.Pinned )
		{
			var bar = _container.SideBar( side );
			if ( bar.Visible && ((Rect)bar.Geometry).IsInside( position ) ) return side;
		}

		if ( position.x < PinZone ) return Side.LeftAutoHideArea;
		if ( position.x >= Width - PinZone ) return Side.RightAutoHideArea;
		if ( position.y < PinZone ) return Side.TopAutoHideArea;
		if ( position.y >= Height - PinZone ) return Side.BottomAutoHideArea;
		return null;
	}

	/// <summary>
	/// The part of a rectangle on one side.
	/// </summary>
	static Rect Part( Rect rect, Side side, float fraction, float length = 0 )
	{
		var width = length > 0 ? length : rect.Width * fraction;
		var height = length > 0 ? length : rect.Height * fraction;

		return side.ToUnpinned() switch
		{
			Side.LeftDockWidgetArea => new Rect( rect.Left, rect.Top, width, rect.Height ),
			Side.RightDockWidgetArea => new Rect( rect.Right - width, rect.Top, width, rect.Height ),
			Side.TopDockWidgetArea => new Rect( rect.Left, rect.Top, rect.Width, height ),
			Side.BottomDockWidgetArea => new Rect( rect.Left, rect.Bottom - height, rect.Width, height ),
			_ => rect
		};
	}

	protected override void OnPaint()
	{
		var to = default( Rect );

		if ( _target is { } target )
		{
			to = target.Area is { IsValid: true } area ? Part( LocalRectOf( area ), target.Side, 0.5f )
				: target.Side.IsPinned() ? Part( LocalRect, target.Side, 0, PinPreview )
				: Part( LocalRect, target.Side, EdgeFraction );
		}

		// It slides from one place to the next
		var shown = Glide( to );
		Paint.Antialiasing = true;

		if ( _target is not null )
		{
			Paint.SetBrushAndPen( Theme.Primary.WithAlpha( 0.14f ), Theme.Primary.WithAlpha( 0.7f ), 1 );
			Paint.DrawRect( shown.Shrink( 1.5f ), Theme.ControlRadius );
		}

		foreach ( var button in _buttons ) PaintButton( button, button.Target == _target );
	}

	/// <summary>
	/// A little window, with the part docks would get filled in.
	/// </summary>
	static void PaintButton( Button button, bool chosen )
	{
		var target = button.Target;

		var line = chosen ? Theme.Primary : BorderColor;

		Paint.SetBrushAndPen( chosen ? Theme.Active : Theme.WidgetBackground, Theme.BorderLight, 1 );
		Paint.DrawRect( button.Rect.Shrink( 1.5f ), Theme.ControlRadius );

		var window = button.Rect.Shrink( 8 );
		Paint.SetBrushAndPen( Theme.ControlBackground, line, 1 );
		Paint.DrawRect( window.Shrink( 0.5f ), 2 );

		Paint.ClearPen();
		Paint.SetBrush( line.WithAlpha( chosen ? 0.8f : 0.45f ) );
		Paint.DrawRect( Part( window.Shrink( 3 ), target.Side, 0.5f ), 1 );

		// An arrow at the edges, which is what tells them from the ones for an area
		if ( target.Area is not null || target.Side == Side.CenterDockWidgetArea ) return;

		var direction = Direction( target.Side );
		var across = new Vector2( -direction.y, direction.x );
		var tip = window.Center + direction * 9;

		Paint.ClearPen();
		Paint.SetBrush( Theme.Text );
		Paint.DrawPolygon( tip, tip - direction * 5 + across * 5, tip - direction * 5 - across * 5 );
	}
}
