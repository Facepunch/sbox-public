using System;

namespace Editor;

partial class Menu
{
	const int IconSize = 16;
	const int CheckSize = 13;
	const int ArrowSize = 14;

	/// <summary>
	/// Between the text and the keys that do the same.
	/// </summary>
	const int KeysGap = 12;

	/// <summary>
	/// How far an icon is from the left of its item.
	/// </summary>
	const int IconLeft = 12;

	// Where each item is, once they've been laid out
	readonly List<Rect> _rects = [];

	bool _measured;
	LayoutSize _wanted;
	float _columnWidth;
	int _columns;
	float _iconSpace;
	bool _arranging;

	/// <summary>
	/// It was given a layout, so it's a popup like any other and has no items of its own.
	/// </summary>
	bool HasOwnLayout => Layout is not null;

	void OnItemsChanged()
	{
		_measured = false;
		if ( _current is not null && !_items.Contains( _current ) ) _current = null;

		if ( Visible ) RequestLayout();
		Update();
	}

	private protected override void OnStyleChanged()
	{
		_measured = false;

		// Being disabled shows in the menu that opens this
		_item?.NotifyChanged();
	}

	private protected override void OnChildrenChanged()
	{
		base.OnChildrenChanged();

		// A widget in it was destroyed, or taken somewhere else
		if ( _items is null ) return;
		for ( var i = _items.Count - 1; i >= 0; i-- )
		{
			if ( _items[i].Hosted is not { } hosted || (hosted.IsValid && hosted.Parent == this) ) continue;

			_widgets.Remove( hosted );
			_items.Remove( _items[i] );
		}
	}

	//
	// Size
	//

	private protected override LayoutSize BaseSizeHint() => HasOwnLayout ? base.BaseSizeHint() : Measure();

	// It has to be able to show everything, so it isn't kept as small as other windows are
	private protected override LayoutSize FittingSize() => HasOwnLayout ? base.FittingSize() : QuerySizeHint();

	/// <summary>
	/// The space around the items.
	/// </summary>
	(Vector2 TopLeft, Vector2 Size) Edges()
	{
		var style = ComputedStyle;
		return (style.ContentRect( default ).Position, style.BoxSize);
	}

	LayoutSize Measure()
	{
		if ( _measured ) return _wanted;
		_measured = true;

		var itemStyle = PartStyle( "item", StyleState.Enabled );
		var boldStyle = PartStyle( "item", StyleState.Enabled | StyleState.Checked );

		var text = 0.0f;
		var keys = 0.0f;
		var hosted = 0.0f;
		_iconSpace = 0;

		foreach ( var item in _items )
		{
			if ( item.IsSeparator ) continue;

			if ( item.Hosted is { } widget )
			{
				if ( !widget.IsExplicitlyHidden ) hosted = MathF.Max( hosted, HostedSize( widget ).Width );
				continue;
			}

			if ( item.HasIcon || item.Checkable ) _iconSpace = IconSize;

			// One that can be checked is bold when it is, and the menu doesn't get wider for that
			OptionPainter.SetFont( item.Checkable ? boldStyle : itemStyle, ComputedStyle );
			text = MathF.Max( text, Paint.MeasureText( item.Label ).x );

			if ( item.Keys.Length == 0 ) continue;
			OptionPainter.SetFont( itemStyle, ComputedStyle );
			keys = MathF.Max( keys, Paint.MeasureText( item.Keys ).x );
		}

		var content = _iconSpace + text + (keys > 0 ? keys + KeysGap : 0);
		_columnWidth = MathF.Max( MathF.Max( content, itemStyle.MinWidth ?? 0 ) + itemStyle.BoxSize.x, hosted );
		if ( _items.Count == 0 ) _columnWidth = 0;

		var size = PlaceItems( _columnWidth );
		var frame = Edges().Size;
		return _wanted = new LayoutSize( LayoutSize.ToUnit( MathF.Ceiling( size.x + frame.x ) ), LayoutSize.ToUnit( MathF.Ceiling( size.y + frame.y ) ) );
	}

	/// <summary>
	/// Put the items under each other, and in more columns if they're taller than the screen. Returns how much room that takes.
	/// </summary>
	Vector2 PlaceItems( float columnWidth )
	{
		var (origin, frame) = Edges();
		var tallest = (_screen ?? ScreenUnits.ScreenAt( this )).WorkArea.Height - frame.y;

		var itemStyle = PartStyle( "item", StyleState.Enabled );
		OptionPainter.SetFont( itemStyle, ComputedStyle );
		var itemHeight = MathF.Max( Paint.MeasureText( "X" ).y, IconSize ) + itemStyle.BoxSize.y;

		var separatorStyle = PartStyle( "separator", StyleState.None );
		var separatorHeight = (separatorStyle.Height ?? 1) + separatorStyle.BoxSize.y;

		_rects.Clear();
		_columns = 1;

		var position = Vector2.Zero;
		var bottom = 0.0f;

		// Only separators that have something on both sides are there, and only one of several in a row
		var afterSeparator = true;
		var last = _items.Count - 1;
		while ( last >= 0 && _items[last].IsSeparator ) last--;

		for ( var i = 0; i < _items.Count; i++ )
		{
			var item = _items[i];

			if ( item.IsSeparator && (afterSeparator || i > last) )
			{
				_rects.Add( default );
				continue;
			}

			afterSeparator = item.IsSeparator;

			var height = item.IsSeparator ? separatorHeight : item.Hosted is { } widget ? HostedHeight( widget, columnWidth ) : itemHeight;

			if ( position.y > 0 && position.y + height > tallest )
			{
				position = new Vector2( position.x + columnWidth, 0 );
				_columns++;
			}

			_rects.Add( new Rect( origin + position, new Vector2( columnWidth, height ) ) );
			position.y += height;
			bottom = MathF.Max( bottom, position.y );
		}

		return new Vector2( columnWidth * _columns, bottom );
	}

	static LayoutSize HostedSize( Widget widget ) => widget.QuerySizeHint().AtLeast( WidgetItem.LeastSize( widget ) ).AtMost( widget.MaxSizeLimit );

	static float HostedHeight( Widget widget, float width )
	{
		if ( widget.IsExplicitlyHidden ) return 0;

		var size = HostedSize( widget );
		if ( !widget.HasHeightForWidth ) return size.Height;

		return Math.Clamp( widget.HeightForWidth( Math.Min( (int)width, widget.MaxSizeLimit.Width ) ), widget.MinSizeLimit.Height, widget.MaxSizeLimit.Height );
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		if ( HasOwnLayout || _arranging ) return;
		_arranging = true;

		if ( contentsChanged ) _measured = false;
		Measure();

		// Open, it stays as big as what's in it
		if ( contentsChanged && Visible )
		{
			AdjustSize();
			Position = KeepOnScreen( Position );
		}

		// If it was made wider than it needs to be, so are they
		if ( _columns == 1 && _items.Count > 0 ) PlaceItems( MathF.Max( _columnWidth, Width - Edges().Size.x ) );

		for ( var i = 0; i < _items.Count; i++ )
		{
			if ( _items[i].Hosted is not { IsValid: true } widget ) continue;

			var rect = (LayoutRect)new( LayoutSize.ToUnit( _rects[i].Left ), LayoutSize.ToUnit( _rects[i].Top ), LayoutSize.ToUnit( _rects[i].Width ), LayoutSize.ToUnit( _rects[i].Height ) );
			widget.SetGeometry( rect );
		}

		_arranging = false;
		Update();
	}

	Option ItemAt( Vector2 position )
	{
		if ( HasOwnLayout || _rects.Count != _items.Count ) return null;

		for ( var i = 0; i < _rects.Count; i++ )
		{
			if ( _rects[i].IsInside( position ) ) return _items[i].IsSeparator ? null : _items[i];
		}

		return null;
	}

	internal Rect RectOf( Option item )
	{
		var index = _items.IndexOf( item );
		return index >= 0 && index < _rects.Count ? _rects[index] : default;
	}

	//
	// Painting
	//

	private protected override void PaintBase()
	{
		if ( HasOwnLayout || _rects.Count != _items.Count ) return;

		for ( var i = 0; i < _items.Count; i++ )
		{
			var item = _items[i];
			if ( item.Hosted is not null ) continue;

			if ( item.IsSeparator )
			{
				if ( _rects[i].Height > 0 ) Paint.DrawBox( _rects[i], PartStyle( "separator", StyleState.None ) );
				continue;
			}

			PaintItem( item, _rects[i] );
		}
	}

	void PaintItem( Option item, Rect rect )
	{
		var active = item == _current && item.Enabled;

		var state = item.Enabled ? StyleState.Enabled : StyleState.Disabled;
		if ( item == _current ) state |= StyleState.Selected;
		if ( item.Checkable ) state |= item.Checked ? StyleState.Checked : StyleState.Unchecked;

		var style = PartStyle( "item", state );
		Paint.DrawBox( rect, style );

		// Being checked or pointed at doesn't move the text, whatever it does to the box
		var normal = PartStyle( "item", StyleState.Enabled );
		var content = normal.ContentRect( rect );
		var color = style.Color ?? ComputedStyle.Color ?? Theme.Text;

		if ( _iconSpace > 0 )
		{
			var icon = new Rect( content.Left - normal.Padding.Left + IconLeft, rect.Top, IconSize, rect.Height );

			if ( item.HasIcon )
			{
				OptionPainter.DrawIcon( item, icon.Align( IconSize, TextFlag.Center ), active );

				// Its icon is where the tick would be
				if ( item.Checkable && item.Checked )
				{
					Paint.ClearPen();
					Paint.SetBrush( Theme.Primary );
					Paint.DrawRect( new Rect( rect.Left, rect.Center.y - 6, 2, 12 ), 1 );
				}
			}
			else if ( item.Checkable && item.Checked )
			{
				Paint.SetPen( color );
				Paint.DrawIcon( icon, "check", CheckSize );
			}

			content.Left += _iconSpace;
		}

		if ( item.Submenu is not null )
		{
			Paint.SetPen( color );
			Paint.DrawIcon( new Rect( content.Right, rect.Top, normal.Padding.Right, rect.Height ), "chevron_right", ArrowSize );
		}

		Paint.SetPen( color );
		OptionPainter.SetFont( style, ComputedStyle );
		Paint.DrawText( content, item.Label, TextFlag.LeftCenter | TextFlag.SingleLine );

		if ( item.Keys.Length == 0 ) return;
		OptionPainter.SetFont( normal, ComputedStyle );
		Paint.DrawText( content, item.Keys, TextFlag.RightCenter | TextFlag.SingleLine );
	}
}
