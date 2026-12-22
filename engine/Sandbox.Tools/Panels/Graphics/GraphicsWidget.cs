using System;
using System.Numerics;

namespace Editor;

/// <summary>
/// An item that's a widget, which works as it does anywhere else. It's drawn in front of the items that aren't.
/// </summary>
public partial class GraphicsWidget : GraphicsItem
{
	static readonly List<GraphicsWidget> _all = new();

	Widget _widget;
	Vector2 _size;

	/// <summary>
	/// An item for a widget. That goes when the item does.
	/// </summary>
	public GraphicsWidget( Widget widget, GraphicsItem parent = null ) : this( parent )
	{
		Widget = widget;
	}

	/// <summary>
	/// An item that hasn't got its widget yet.
	/// </summary>
	public GraphicsWidget( GraphicsItem parent = null ) : base( parent )
	{
		_all.Add( this );
	}

	/// <summary>
	/// The widget. One that was here before is hidden, with no parent.
	/// </summary>
	public Widget Widget
	{
		get => _widget;
		set
		{
			if ( _widget == value ) return;

			Release();
			_widget = value;
			PrepareGeometryChange();
		}
	}

	/// <summary>
	/// The size of the widget, before it's zoomed.
	/// </summary>
	public override Vector2 Size
	{
		get => _widget.IsValid() ? _widget.Size : _size;
		set
		{
			_size = value;
			if ( _widget.IsValid() ) _widget.Size = value;
			PrepareGeometryChange();
		}
	}

	/// <summary>
	/// Don't fill in behind the widget. Nothing does.
	/// </summary>
	public bool TranslucentBackground { get; set; }

	/// <inheritdoc cref="TranslucentBackground"/>
	public bool NoSystemBackground { get; set; } = true;

	/// <summary>
	/// Put the widgets in a view where their items are.
	/// </summary>
	internal static void PlaceAll( GraphicsView view )
	{
		for ( var i = _all.Count - 1; i >= 0; i-- )
		{
			// One whose widget is gone goes too, along with what's in it
			if ( i < _all.Count && _all[i].GraphicsView == view ) _all[i].Place( view );
		}
	}

	void Place( GraphicsView view )
	{
		if ( _widget is null ) return;

		if ( !_widget.IsValid )
		{
			Destroy();
			return;
		}

		if ( _widget.Parent != view )
		{
			_widget.Parent = view;
			_widget.Visible = true;
			view.RaiseBars();
		}

		_widget.Placement = Matrix3x2.CreateTranslation( -HandlePosition * Size ) * SceneTransform * view.ViewFromScene;
	}

	/// <summary>
	/// The item isn't in a view any more, so nor is the widget.
	/// </summary>
	internal void Release()
	{
		if ( !_widget.IsValid() || _widget.Placement is null ) return;

		_widget.Placement = null;
		_widget.Parent = null;
	}

	internal override void Shutdown()
	{
		base.Shutdown();
		_all.Remove( this );

		if ( _widget.IsValid() ) _widget.Destroy();
	}
}
