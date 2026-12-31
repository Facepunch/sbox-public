using System;
using System.Numerics;

namespace Editor;

public partial class GraphicsView
{
	bool _antialiasing;
	bool _textAntialiasing;
	bool _bilinearFiltering;
	bool _paintingEnabled;
	Pixmap _background;

	/// <summary>
	/// Smooth the edges of what items draw, unless they say otherwise.
	/// </summary>
	public bool Antialiasing
	{
		set
		{
			_antialiasing = value;
			Update();
		}
	}

	/// <summary>
	/// Smooth the edges of the text items draw, unless they say otherwise.
	/// </summary>
	public bool TextAntialiasing
	{
		set
		{
			_textAntialiasing = value;
			Update();
		}
	}

	/// <summary>
	/// Blend between the pixels of images drawn at another size, unless the item says otherwise.
	/// </summary>
	public bool BilinearFiltering
	{
		set
		{
			_bilinearFiltering = value;
			Update();
		}
	}

	/// <summary>
	/// Tile an image behind the items. It moves and zooms with the scene.
	/// </summary>
	public void SetBackgroundImage( string image )
	{
		SetBackgroundImage( Pixmap.FromFile( image ) );
	}

	/// <inheritdoc cref="SetBackgroundImage(string)"/>
	public void SetBackgroundImage( Pixmap image )
	{
		if ( image is null ) return;

		_background = image;
		Update();
	}

	private protected override void PaintBase()
	{
		_painting = true;

		try
		{
			Paint.ResetTransform();
			Paint.Clip( new Rect( 0, _bars.Area ) );
			PaintScene( ViewFromScene, new Rect( 0, _bars.Area ), _background );
			PaintRubberBand();
		}
		finally
		{
			_painting = false;
		}
	}

	/// <summary>
	/// How many items were drawn the last time, rather than being out of view.
	/// </summary>
	internal int ItemsDrawn { get; private set; }

	/// <summary>
	/// Draw what an area shows of the scene, looking through a transform to it.
	/// </summary>
	void PaintScene( in Matrix3x2 transform, Rect area, Pixmap background )
	{
		ItemsDrawn = 0;
		_paintingEnabled = Enabled;
		if ( !Matrix3x2.Invert( transform, out var inverse ) ) return;

		if ( background is { Width: > 0 } )
		{
			// A little past the edges, so they aren't smoothed
			var visible = SceneMath.Bounds( area.Grow( 2 ), inverse );
			using var _ = BeginItem( transform, visible, StateFlag.None );
			Paint.ClearPen();
			Paint.SetBrush( background );
			Paint.DrawRect( visible );
		}

		PaintItems( Scene.Roots.Sorted, transform, area );
	}

	void PaintItems( ReadOnlySpan<GraphicsItem> items, in Matrix3x2 parent, in Rect area )
	{
		foreach ( var item in items )
		{
			// Gone since, because of one that was painted
			if ( !item.IsValid() ) continue;

			var transform = item.ParentTransform * parent;
			var bounds = item.BoundingRect;
			var visible = SceneMath.Touches( SceneMath.Bounds( bounds, transform ), area );

			if ( item.Stack is not { } stack )
			{
				if ( visible ) PaintItem( item, transform, bounds );
				continue;
			}

			var children = stack.Sorted;
			var behind = GraphicsScene.CountBehind( children );

			if ( item.ClipChildren )
			{
				if ( !visible ) continue;
				using ( ClipItem( transform, bounds ) ) PaintItems( children[..behind], transform, area );
				PaintItem( item, transform, bounds );
				using ( ClipItem( transform, bounds ) ) PaintItems( children[behind..], transform, area );
				continue;
			}

			PaintItems( children[..behind], transform, area );
			if ( visible ) PaintItem( item, transform, bounds );
			PaintItems( children[behind..], transform, area );
		}
	}

	void PaintItem( GraphicsItem item, in Matrix3x2 transform, in Rect bounds )
	{
		ItemsDrawn++;

		var size = item.Size;
		var origin = -item.HandlePosition * size;
		var placed = origin == Vector2.Zero ? transform : Matrix3x2.CreateTranslation( origin ) * transform;

		using var _ = BeginItem( placed, new Rect( 0, size ), GetState( item ) );
		if ( item.Clip ) Paint.Clip( new Rect( bounds.Position - origin, bounds.Size ) );
		item.SendPaint();
	}

	IDisposable BeginItem( in Matrix3x2 transform, in Rect rect, StateFlag state )
	{
		var scope = Paint.BeginItem( transform, rect, state );
		Paint.Antialiasing = _antialiasing;
		Paint.TextAntialiasing = _textAntialiasing;
		Paint.BilinearFiltering = _bilinearFiltering;
		return scope;
	}

	static IDisposable ClipItem( in Matrix3x2 transform, in Rect bounds )
	{
		var scope = Paint.BeginItem( transform, bounds, StateFlag.None );
		Paint.Clip( bounds );
		return scope;
	}

	StateFlag GetState( GraphicsItem item )
	{
		var state = StateFlag.None;
		if ( _paintingEnabled ) state |= StateFlag.Enabled;
		if ( item.Selected ) state |= StateFlag.Selected;
		if ( item == _grabber ) state |= StateFlag.Sunken;
		if ( item == _focusItem && IsFocused ) state |= StateFlag.HasFocus;
		if ( _hovered.Contains( item ) ) state |= StateFlag.MouseOver;
		return state;
	}

	/// <summary>
	/// Save a picture of every item, whether it's in view or not. Whether that worked.
	/// </summary>
	public bool Capture( string path )
	{
		var bounds = Scene.ItemsBounds;
		var size = new Vector2( MathF.Ceiling( bounds.Width ), MathF.Ceiling( bounds.Height ) );
		if ( size.x < 1 || size.y < 1 ) return false;

		var pixmap = new Pixmap( size );
		using ( Paint.ToPixmap( pixmap ) ) PaintTo( new Rect( 0, size ), Matrix3x2.CreateTranslation( -bounds.Position ) );
		return pixmap.SavePng( path );
	}

	/// <summary>
	/// Draw the items with whatever <see cref="Paint"/> is drawing on.
	/// </summary>
	internal void PaintTo( Rect area, in Matrix3x2 transform, bool withBackground = false )
	{
		_painting = true;

		try
		{
			PaintScene( transform, area, withBackground ? _background : null );
		}
		finally
		{
			_painting = false;
		}
	}
}
