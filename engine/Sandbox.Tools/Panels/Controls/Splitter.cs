using System;
using System.Buffers.Binary;

namespace Editor;

/// <summary>
/// Split frame, allows dragging to resize panels
/// </summary>
public class Splitter : Frame
{
	const int DefaultHandleWidth = 4;

	/// <summary>
	/// How far past the smallest a pane can be the handle is dragged before the pane collapses.
	/// </summary>
	const int CollapseDistance = 40;

	const int StateMarker = 0xff;
	const int StateVersion = 1;

	sealed class Pane
	{
		public Widget Widget;
		public SplitterHandle Handle;

		/// <summary>How long it's meant to be, or -1 to go by what the widget wants.</summary>
		public int Size = -1;

		/// <summary>Where it is along the splitter.</summary>
		public int Position;
		public int Length;

		public bool Collapsed;
		public bool? Collapsible;
		public int Stretch;
	}

	readonly List<Pane> _panes = new();

	bool _horizontal = true;
	bool _childrenCollapsible = true;
	bool _opaqueResizeSet;
	int _handleWidth = -1;
	bool _syncing;

	internal Splitter() : this( null )
	{
	}

	/// <summary>
	/// A horizontal splitter: what's in it goes side by side.
	/// </summary>
	public Splitter( Widget parent ) : base( parent )
	{
		ArrangesItself = true;
		SetSizeMode( SizeMode.Flexible, SizeMode.Default );
	}

	/// <summary>
	/// Add a widget after the others. One that's already here moves to the end.
	/// </summary>
	public void AddWidget( Widget w )
	{
		if ( _panes.Find( x => x.Widget == w ) is { } pane )
		{
			_panes.Remove( pane );
			_panes.Add( pane );
			Recalculate();
			return;
		}

		var show = Visible && !w.IsExplicitlyHidden;

		// Laid out once it's shown. Before that it'd get no room, and forget how big it was.
		_syncing = true;
		w.Parent = this;
		if ( show ) w.Show();
		_syncing = false;

		SyncPanes();
	}

	/// <summary>
	/// Add a widget before the one at an index, or move it there. Past the last one is the end.
	/// </summary>
	internal void InsertWidget( int index, Widget w )
	{
		AddWidget( w );

		var pane = _panes.Find( x => x.Widget == w );
		if ( pane is null || index >= _panes.Count - 1 ) return;

		_panes.Remove( pane );
		_panes.Insert( Math.Max( index, 0 ), pane );
		Recalculate();
	}

	internal int Count => _panes.Count;
	internal Widget WidgetAt( int index ) => _panes[index].Widget;
	internal int IndexOf( Widget w ) => _panes.FindIndex( x => x.Widget == w );

	/// <summary>
	/// Whether panes can be dragged shut, other than those told on their own.
	/// </summary>
	internal bool ChildrenCollapsible
	{
		get => _childrenCollapsible;
		set => _childrenCollapsible = value;
	}

	private protected override void OnChildrenChanged()
	{
		base.OnChildrenChanged();
		SyncPanes();
	}

	/// <summary>
	/// Have a pane for each child, and none for those that left.
	/// </summary>
	void SyncPanes()
	{
		if ( _syncing || !IsValid ) return;
		_syncing = true;

		var changed = false;

		for ( var i = _panes.Count - 1; i >= 0; i-- )
		{
			var pane = _panes[i];
			if ( pane.Widget is { IsValid: true, IsWindow: false } && pane.Widget.Parent == this ) continue;

			_panes.RemoveAt( i );
			pane.Handle.Destroy();
			changed = true;
		}

		using ( var children = new PooledList<Widget>( ChildList ) )
		{
			foreach ( var child in children.List )
			{
				if ( child is SplitterHandle || child.IsWindow || !child.IsValid || _panes.Exists( x => x.Widget == child ) ) continue;

				var pane = new Pane { Widget = child, Handle = new SplitterHandle( this ) };
				_panes.Add( pane );
				changed = true;
			}
		}

		_syncing = false;
		if ( changed ) Recalculate();
	}

	/// <summary>
	/// Whether the widgets are side by side. Setting it makes them, whatever it's set to.
	/// </summary>
	public bool IsHorizontal
	{
		get => _horizontal;
		set => SetOrientation( true );
	}

	/// <summary>
	/// Whether the widgets are on top of each other. Setting it makes them, whatever it's set to.
	/// </summary>
	public bool IsVertical
	{
		get => !_horizontal;
		set => SetOrientation( false );
	}

	private protected void SetOrientation( bool horizontal )
	{
		if ( _horizontal == horizontal ) return;
		_horizontal = horizontal;

		SetSizeMode( VerticalSizeMode, HorizontalSizeMode );

		foreach ( var pane in _panes ) pane.Handle.OnOrientation();
		Recalculate();
	}

	/// <summary>
	/// Resize what's in it while a handle is dragged. Otherwise that waits until it's let go of.
	/// </summary>
	public bool OpaqueResize
	{
		get;
		set
		{
			field = value;
			_opaqueResizeSet = true;
		}
	} = true;

	/// <summary>
	/// How thick the handles between the widgets are.
	/// </summary>
	public int HandleWidth
	{
		get
		{
			if ( _handleWidth >= 0 ) return _handleWidth;

			var style = PartStyle( "handle", _horizontal ? StyleState.Horizontal : StyleState.Vertical );
			return LayoutSize.ToUnit( (_horizontal ? style.Width : style.Height) ?? DefaultHandleWidth );
		}
		set
		{
			if ( _handleWidth == value ) return;
			_handleWidth = value;
			Recalculate();
		}
	}

	/// <summary>
	/// Set how a pane shares extra space with the others that have a stretch. Ones without keep their size, unless none do.
	/// </summary>
	public void SetStretch( int cell, int stretch )
	{
		if ( cell < 0 || cell >= _panes.Count || _panes[cell].Stretch == stretch ) return;
		_panes[cell].Stretch = stretch;
		Recalculate();
	}

	/// <summary>
	/// Whether a pane can be dragged shut. They can unless told otherwise.
	/// </summary>
	public void SetCollapsible( int index, bool collapsible )
	{
		if ( index < 0 || index >= _panes.Count ) return;
		_panes[index].Collapsible = collapsible;
	}

	/// <summary>
	/// Set the panes' sizes, in order: the sizes it lays them out by from then on, as dragging a handle sets them. A
	/// pane with a stretch factor takes its share of the space by its size; one without keeps its size.
	/// </summary>
	public void SetSizes( params int[] sizes )
	{
		if ( sizes.Length != _panes.Count ) return;
		ApplySizes( sizes );
		Arrange();
	}

	void ApplySizes( int[] sizes )
	{
		for ( var i = 0; i < _panes.Count; i++ )
		{
			var pane = _panes[i];
			var least = Along( WidgetItem.LeastSize( pane.Widget ) );

			pane.Size = Math.Max( i < sizes.Length ? sizes[i] : 0, 0 );
			pane.Collapsed = pane.Size == 0 && least > 0 && CanCollapse( i );
			if ( !pane.Collapsed ) pane.Size = Math.Max( pane.Size, least );
		}
	}

	//
	// State
	//

	/// <summary>
	/// Save the splitter layout as Base64 for <see cref="RestoreState"/>.
	/// </summary>
	public string SaveState()
	{
		// Big-endian, and in this order, as layouts have always been saved
		var state = new byte[12 + _panes.Count * 4 + 1 + 4 + 1 + 4 + 1];
		BinaryPrimitives.WriteInt32BigEndian( state, StateMarker );
		BinaryPrimitives.WriteInt32BigEndian( state.AsSpan( 4 ), StateVersion );
		BinaryPrimitives.WriteInt32BigEndian( state.AsSpan( 8 ), _panes.Count );

		for ( var i = 0; i < _panes.Count; i++ )
			BinaryPrimitives.WriteInt32BigEndian( state.AsSpan( 12 + i * 4 ), _panes[i].Collapsed ? 0 : _panes[i].Size );

		var rest = state.AsSpan( 12 + _panes.Count * 4 );
		rest[0] = _childrenCollapsible ? (byte)1 : (byte)0;
		BinaryPrimitives.WriteInt32BigEndian( rest[1..], HandleWidth );
		rest[5] = OpaqueResize ? (byte)1 : (byte)0;
		BinaryPrimitives.WriteInt32BigEndian( rest[6..], (int)(_horizontal ? Orientation.Horizontal : Orientation.Vertical) );
		rest[10] = _opaqueResizeSet ? (byte)1 : (byte)0;

		return Convert.ToBase64String( state );
	}

	/// <summary>
	/// Restore a layout previously captured by <see cref="SaveState"/>.
	/// </summary>
	public void RestoreState( string state )
	{
		ReadOnlySpan<byte> data = DecodeLayoutState( state );

		if ( data.Length < 12 || BinaryPrimitives.ReadInt32BigEndian( data ) != StateMarker ) return;
		if ( BinaryPrimitives.ReadInt32BigEndian( data[4..] ) is < 0 or > StateVersion ) return;

		var count = BinaryPrimitives.ReadInt32BigEndian( data[8..] );
		if ( count < 0 || count > (data.Length - 12) / 4 ) return;

		var sizes = new int[count];
		for ( var i = 0; i < count; i++ )
			sizes[i] = BinaryPrimitives.ReadInt32BigEndian( data[(12 + i * 4)..] );

		var rest = data[(12 + count * 4)..];
		if ( rest.Length >= 10 )
		{
			_childrenCollapsible = rest[0] != 0;
			HandleWidth = BinaryPrimitives.ReadInt32BigEndian( rest[1..] );
			OpaqueResize = rest[5] != 0;
			SetOrientation( BinaryPrimitives.ReadInt32BigEndian( rest[6..] ) != (int)Orientation.Vertical );
			if ( rest.Length >= 11 ) _opaqueResizeSet = rest[10] != 0;
		}

		ApplySizes( sizes );
		Arrange();
	}

	//
	// Laying out
	//

	int Along( LayoutSize size ) => _horizontal ? size.Width : size.Height;
	int Across( LayoutSize size ) => _horizontal ? size.Height : size.Width;
	LayoutSize Oriented( int along, int across ) => _horizontal ? new( along, across ) : new( across, along );

	int Start => _horizontal ? LayoutArea.X : LayoutArea.Y;
	int Length => Along( LayoutArea.Size );

	bool CanCollapse( int index ) => index < 0 || index >= _panes.Count || (_panes[index].Collapsible ?? _childrenCollapsible);

	/// <summary>
	/// How long a pane is meant to be. The first time that's what the widget wants.
	/// </summary>
	int StoredSize( Pane pane )
	{
		if ( pane.Size >= 0 ) return pane.Size;

		var hint = pane.Widget.QuerySizeHint();
		var actual = Along( pane.Widget.Geometry.Size );

		pane.Size = hint.Width < 0 || hint.Height < 0 || (pane.Widget.WasResized && actual > Along( hint )) ? actual : Along( hint );
		if ( pane.Stretch > 1 ) pane.Size *= pane.Stretch;
		return pane.Size;
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		if ( contentsChanged ) Recalculate();
		else Arrange();
	}

	/// <summary>
	/// Something came, went or changed what sizes it can be.
	/// </summary>
	void Recalculate()
	{
		if ( !IsValid ) return;

		var first = true;
		var anythingOpen = false;

		foreach ( var pane in _panes )
		{
			// A handle belongs to the pane after it
			var hidden = pane.Widget.Hidden;
			var showHandle = !first && !hidden;
			if ( pane.Handle.Hidden == showHandle ) pane.Handle.Visible = showHandle;

			if ( hidden ) continue;
			first = false;
			anythingOpen |= !pane.Collapsed;
		}

		if ( !anythingOpen )
		{
			foreach ( var pane in _panes ) pane.Collapsed = false;
		}

		if ( !Visible && !Appearing ) return;

		var margins = Along( UnitMargins.Size );
		var most = margins;
		var least = Across( UnitMargins.Size );
		var acrossMost = LayoutSize.WidgetUnlimited;

		foreach ( var pane in _panes )
		{
			if ( pane.Widget.Hidden ) continue;
			if ( !pane.Handle.Hidden ) most += HandleWidth;

			var limit = pane.Widget.MaxSizeLimit;
			most = Math.Min( most + Along( limit ), LayoutSize.WidgetUnlimited );
			least = Math.Max( least, Across( WidgetItem.LeastSize( pane.Widget ) ) );
			if ( Across( limit ) > 0 ) acrossMost = Math.Min( acrossMost, Across( limit ) );
		}

		if ( first ) most = LayoutSize.WidgetUnlimited;
		LimitSize( Oriented( most, Math.Max( acrossMost, least ) ) );

		Arrange();
		UpdateGeometry();
	}

	/// <summary>
	/// Share the space out between the panes.
	/// </summary>
	void Arrange()
	{
		if ( _panes.Count == 0 ) return;

		Span<LayoutCell> cells = _panes.Count <= 16 ? stackalloc LayoutCell[_panes.Count * 2] : new LayoutCell[_panes.Count * 2];
		var allStretch = !_panes.Exists( static x => x.Stretch != 0 );

		for ( var i = 0; i < _panes.Count; i++ )
		{
			var pane = _panes[i];

			cells[i * 2] = pane.Handle.Hidden
				? new LayoutCell { Empty = true }
				: new LayoutCell { Hint = HandleWidth, Min = HandleWidth, Max = HandleWidth };

			if ( pane.Widget.Hidden || pane.Collapsed )
			{
				cells[i * 2 + 1] = new LayoutCell { Empty = true };
				continue;
			}

			var cell = new LayoutCell
			{
				Min = Along( WidgetItem.LeastSize( pane.Widget ) ),
				Max = Along( pane.Widget.MaxSizeLimit )
			};

			if ( allStretch || pane.Stretch != 0 )
			{
				cell.Stretch = StoredSize( pane );
				cell.Hint = cell.Min;
				cell.Expands = true;
			}
			else
			{
				cell.Hint = Math.Max( StoredSize( pane ), cell.Min );
			}

			cells[i * 2 + 1] = cell;
		}

		LayoutLine.Distribute( cells, Start, Length );

		for ( var i = 0; i < _panes.Count; i++ )
			Place( _panes[i], cells[i * 2 + 1].Position, cells[i * 2 + 1].Size );
	}

	LayoutRect Slice( int position, int length )
	{
		var area = LayoutArea;
		return _horizontal ? new( position, area.Y, length, area.Height ) : new( area.X, position, area.Width, length );
	}

	void Place( Pane pane, int position, int length )
	{
		pane.Position = position;
		pane.Length = length;

		// A collapsed one keeps its handle, so it can be dragged open again: it's out of sight, not hidden
		var rect = Slice( position, length );
		if ( pane.Collapsed ) rect = rect with { X = -rect.Width - 1, Y = -rect.Height - 1 };
		pane.Widget.SetGeometry( rect );

		if ( !pane.Handle.Hidden ) pane.Handle.SetGeometry( Slice( position - HandleWidth, HandleWidth ) );
	}

	private protected override LayoutSize BaseSizeHint()
	{
		var along = 0;
		var across = 0;

		foreach ( var pane in _panes )
		{
			if ( pane.Widget.Hidden ) continue;

			var hint = pane.Widget.QuerySizeHint();
			if ( hint.Width < 0 || hint.Height < 0 ) continue;

			along += Along( hint );
			across = Math.Max( across, Across( hint ) );
		}

		return Oriented( along, across ) + UnitMargins.Size;
	}

	private protected override LayoutSize BaseMinimumSizeHint()
	{
		var along = 0;
		var across = 0;
		var first = true;

		foreach ( var pane in _panes )
		{
			if ( pane.Widget.Hidden ) continue;

			var least = WidgetItem.LeastSize( pane.Widget );
			along += Along( least ) + (first ? 0 : HandleWidth);
			across = Math.Max( across, Across( least ) );
			first = false;
		}

		return Oriented( along, across ) + UnitMargins.Size;
	}

	//
	// Dragging
	//

	int IndexOf( SplitterHandle handle ) => _panes.FindIndex( x => x.Handle == handle );

	/// <summary>
	/// Move a handle, pushing the panes past it along when they can't get any smaller.
	/// </summary>
	void MoveHandle( SplitterHandle handle, int position )
	{
		var index = IndexOf( handle );
		if ( index <= 0 ) return;

		position = Allowed( position, index, out var min, out var max );

		var old = _panes[index].Position;
		var positions = new int[_panes.Count];
		var lengths = new int[_panes.Count];

		Push( false, position, index, CanCollapse( index ) && position > max, positions, lengths );
		Push( true, position, index - 1, CanCollapse( index - 1 ) && position < min, positions, lengths );

		// Whichever is getting out of the way goes first
		var leftwards = position < old;
		for ( var n = 0; n < _panes.Count; n++ )
		{
			var i = leftwards ? n : _panes.Count - 1 - n;
			var pane = _panes[i];
			if ( pane.Widget.Hidden ) continue;

			pane.Collapsed = lengths[i] <= 0 && Along( WidgetItem.LeastSize( pane.Widget ) ) > 0;
			Place( pane, positions[i], lengths[i] );
		}

		// A hidden one comes back as big as it was
		foreach ( var pane in _panes )
		{
			if ( !pane.Widget.Hidden ) pane.Size = pane.Length;
		}

		OnHandleMoved();
	}

	/// <summary>
	/// The user moved a handle.
	/// </summary>
	private protected virtual void OnHandleMoved() { }

	/// <summary>
	/// Every pane's size as it is, for a splitter that's kept the same.
	/// </summary>
	private protected int[] CurrentSizes()
	{
		var sizes = new int[_panes.Count];
		for ( var i = 0; i < sizes.Length; i++ ) sizes[i] = _panes[i].Collapsed ? 0 : StoredSize( _panes[i] );
		return sizes;
	}

	/// <summary>
	/// How long every pane is on screen. A hidden one is as long as it would be, or 0 if nobody knows.
	/// </summary>
	internal int[] Sizes()
	{
		var sizes = new int[_panes.Count];

		for ( var i = 0; i < sizes.Length; i++ )
		{
			var pane = _panes[i];
			sizes[i] = pane.Collapsed ? 0 : pane.Widget.Hidden || pane.Length <= 0 ? Math.Max( pane.Size, 0 ) : pane.Length;
		}

		return sizes;
	}

	/// <summary>
	/// The sizes the panes are laid out by. -1 is one that goes by what its widget wants.
	/// </summary>
	internal int[] StoredSizes
	{
		get => _panes.Select( static x => x.Size ).ToArray();
		set
		{
			for ( var i = 0; i < _panes.Count && i < value.Length; i++ ) _panes[i].Size = value[i];
			Arrange();
		}
	}

	void Push( bool backwards, int position, int index, bool mayCollapse, int[] positions, int[] lengths )
	{
		var step = backwards ? -1 : 1;

		for ( ; index >= 0 && index < _panes.Count; index += step, mayCollapse = CanCollapse( index ) )
		{
			var pane = _panes[index];
			if ( pane.Widget.Hidden ) continue;

			var handle = pane.Handle.Hidden ? 0 : HandleWidth;
			var length = backwards ? position - pane.Position : pane.Position + pane.Length - position - handle;

			if ( length > 0 || (!pane.Collapsed && !mayCollapse) )
				length = Math.Max( Math.Min( length, Along( pane.Widget.MaxSizeLimit ) ), Along( WidgetItem.LeastSize( pane.Widget ) ) );
			else
				length = 0;

			positions[index] = backwards ? position - length : position + handle;
			lengths[index] = length;
			position = backwards ? position - length - handle : position + handle + length;
		}
	}

	/// <summary>
	/// The nearest place to a position that a handle can go: between the smallest and largest the panes either side can be,
	/// or beyond, where they collapse.
	/// </summary>
	int Allowed( int position, int index, out int min, out int max )
	{
		var (minBefore, maxBefore, collapseBefore) = (0, 0, 0);
		var (minAfter, maxAfter, collapseAfter) = (0, 0, 0);

		for ( var i = 0; i < _panes.Count; i++ )
		{
			var pane = _panes[i];
			if ( pane.Widget.Hidden ) continue;

			var handle = pane.Handle.Hidden ? 0 : HandleWidth;
			var least = Along( WidgetItem.LeastSize( pane.Widget ) );
			var most = Along( pane.Widget.MaxSizeLimit );
			var counted = pane.Collapsed ? 0 : least;

			if ( i < index )
			{
				minBefore = Math.Min( minBefore + handle + counted, LayoutSize.WidgetUnlimited );
				maxBefore = Math.Min( maxBefore + handle + most, LayoutSize.WidgetUnlimited );
				collapseBefore = CanCollapse( i ) ? counted : 0;
			}
			else
			{
				// The first of these is the one the handle belongs to
				if ( i == index && CanCollapse( i ) ) collapseAfter = counted;
				minAfter = Math.Min( minAfter + handle + counted, LayoutSize.WidgetUnlimited );
				maxAfter = Math.Min( maxAfter + handle + most, LayoutSize.WidgetUnlimited );
			}
		}

		min = Start + Math.Max( minBefore, Length - maxAfter );
		max = Math.Max( Start + Math.Min( maxBefore, Length - minAfter ), min );

		var farMin = Math.Min( min, Start + minBefore - collapseBefore );
		var farMax = Math.Max( max, Start + Length - (minAfter - collapseAfter) );

		if ( position < min ) return Collapses( min - position, min - farMin ) ? farMin : min;
		if ( position > max ) return Collapses( position - max, farMax - max ) ? farMax : max;
		return position;
	}

	static bool Collapses( int distance, int room ) => distance > room / 2 && distance >= Math.Min( CollapseDistance, room );

	/// <summary>
	/// What's dragged between two panes.
	/// </summary>
	sealed class SplitterHandle : Widget
	{
		readonly Splitter _splitter;

		int? _held;
		int _dragged;

		public SplitterHandle( Splitter splitter ) : base( splitter )
		{
			_splitter = splitter;
			Visible = false;
			OnOrientation();
		}

		public void OnOrientation() => Cursor = _splitter._horizontal ? CursorShape.SplitH : CursorShape.SplitV;

		private protected override void DrawContents( Painter painter, Rect rect, float scale )
		{
			var state = _splitter._horizontal ? StyleState.Horizontal : StyleState.Vertical;
			if ( IsUnderMouse ) state |= StyleState.Hover;
			if ( _held is not null ) state |= StyleState.Pressed;
			_splitter.PartStyle( "handle", state ).DrawBox( painter, rect, scale );
		}

		int Along( Vector2 position ) => (int)MathF.Floor( _splitter._horizontal ? position.x : position.y );

		protected override void OnMousePress( MouseEvent e )
		{
			if ( !e.LeftMouseButton ) return;
			e.Accepted = true;

			_held = Along( e.LocalPosition );
			_dragged = Along( Position );
			Update();
		}

		protected override void OnMouseMove( MouseEvent e )
		{
			if ( _held is not { } held ) return;

			_dragged = Along( Position + e.LocalPosition ) - held;
			if ( _splitter.OpaqueResize ) _splitter.MoveHandle( this, _dragged );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			if ( _held is null || !e.LeftMouseButton ) return;
			e.Accepted = true;
			_held = null;

			if ( !_splitter.OpaqueResize ) _splitter.MoveHandle( this, _dragged );
			Update();
		}
	}
}
