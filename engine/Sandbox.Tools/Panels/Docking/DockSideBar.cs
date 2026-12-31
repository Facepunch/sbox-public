using System;
using Feature = Editor.DockManager.DockWidgetFeature;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// The tabs of the docks pinned to one side of a container. It's only there while there are some.
/// </summary>
internal sealed class DockSideBar : Widget
{
	public const int Thickness = 29;
	const int Spacing = 12;

	readonly DockContainer _container;
	readonly Side _side;
	readonly List<Tab> _tabs = new();

	public DockSideBar( DockContainer container, Side side ) : base( container )
	{
		_container = container;
		_side = side;
		ArrangesItself = true;
		Visible = false;
	}

	/// <summary>
	/// A dock was pinned here or taken off, or opened or closed.
	/// </summary>
	public void OnPinnedChanged()
	{
		// The status bar has them instead
		if ( IsInStatusBar )
		{
			_container.Manager.Drawers.OnPinnedChanged();
			return;
		}

		foreach ( var tab in _tabs.Where( x => !_container.Pinned.Contains( x.Pinned ) ).ToArray() )
		{
			_tabs.Remove( tab );
			tab.Destroy();
		}

		foreach ( var pinned in _container.Pinned )
		{
			if ( pinned.Side == _side && !_tabs.Exists( x => x.Pinned == pinned ) ) _tabs.Add( new Tab( this, pinned ) );
		}

		foreach ( var tab in _tabs )
		{
			tab.Visible = !tab.Pinned.Dock.IsClosed;
			tab.ToolTip = tab.Pinned.Dock.TabTooltip ?? "";
			tab.Update();
		}

		Visible = _tabs.Exists( static x => !x.Pinned.Dock.IsClosed );
		ArrangeParts( true );
	}

	bool IsInStatusBar => _side == Side.BottomAutoHideArea && _container.Floating is null && _container.Manager.Drawers is { IsValid: true };

	public bool IsOverTab( DockPinned pinned ) => _tabs.Exists( x => x.Pinned == pinned && x.IsUnderMouse );

	internal Widget TabOf( DockWidget dock ) => _tabs.Find( x => x.Pinned.Dock == dock );

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var position = 0;

		foreach ( var tab in _tabs )
		{
			if ( tab.Pinned.Dock.IsClosed ) continue;

			var length = tab.WantedLength;
			tab.SetGeometry( _side.IsSideways()
				? new LayoutRect( _side == Side.RightAutoHideArea ? 1 : 0, position, Thickness - 1, length )
				: new LayoutRect( position, _side == Side.BottomAutoHideArea ? 1 : 0, length, Thickness - 1 ) );
			position += length + Spacing;
		}
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.WindowBackground );
		Paint.DrawRect( LocalRect );

		Paint.SetBrush( Theme.Border );
		Paint.DrawRect( _side switch
		{
			Side.LeftAutoHideArea => LocalRect with { Left = Width - 1 },
			Side.RightAutoHideArea => LocalRect with { Width = 1 },
			Side.TopAutoHideArea => LocalRect with { Top = Height - 1 },
			_ => LocalRect with { Height = 1 }
		} );
	}

	/// <summary>
	/// What can be done with a pinned dock, from its tab.
	/// </summary>
	internal static DockMenu CreateMenu( DockManager manager, DockPinned pinned )
	{
		var dock = pinned.Dock;
		var pinnable = dock.Has( Feature.Pinnable );

		var menu = new DockMenu();
		menu.Add( "Detach", dock.Float, dock.Has( Feature.Floatable ) );
		menu.Add( "Pin To...", DockTitleBar.PinMenu( dock.Pin ), pinnable );
		menu.Add( "Unpin (Dock)", () => manager.Unpin( pinned ), pinnable );
		menu.AddSeparator();
		menu.Add( "Close", dock.CloseDockWidget, dock.Has( Feature.Closable ) );
		return menu;
	}

	/// <summary>
	/// Hovering it for a moment slides the dock out, and so does clicking it. Clicking it again puts the dock back.
	/// </summary>
	sealed class Tab : Widget
	{
		const int BorderSize = 6;
		const int IconSize = 10;
		const int Spare = 4;

		readonly DockSideBar _bar;
		Vector2? _pressed;
		Vector2 _pressedScreen;

		public Tab( DockSideBar bar, DockPinned pinned ) : base( bar )
		{
			_bar = bar;
			Pinned = pinned;
		}

		public DockPinned Pinned { get; }
		DockWidget Dock => Pinned.Dock;
		DockManager Manager => _bar._container.Manager;

		bool HasIcon => !string.IsNullOrEmpty( Dock.Icon );

		public int WantedLength
		{
			get
			{
				Paint.SetDefaultFont( weight: 500 );
				return (int)MathF.Ceiling( Paint.MeasureText( Dock.WindowTitle ).x ) + Spare * 2 + (HasIcon ? IconSize + Spare : 0);
			}
		}

		protected override void OnMouseEnter()
		{
			base.OnMouseEnter();
			Update();
			Manager.HoverPinned( Pinned, true );
		}

		protected override void OnMouseLeave()
		{
			base.OnMouseLeave();
			Update();
			Manager.HoverPinned( Pinned, false );
		}

		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;
			if ( !e.LeftMouseButton ) return;

			_pressed = e.LocalPosition;
			_pressedScreen = e.ScreenPosition;
		}

		protected override void OnMouseMove( MouseEvent e )
		{
			if ( _pressed is not { } pressed ) return;

			if ( DockDrag.Current is { } drag )
			{
				drag.Move( e.ScreenPosition );
				return;
			}

			if ( (e.ScreenPosition - _pressedScreen).Length < DockDrag.StartDistance ) return;
			if ( !Dock.Has( Feature.Floatable ) && !Dock.Has( Feature.Movable ) ) return;

			DockDrag.Start( Dock, pressed );
			DockDrag.Current?.Move( e.ScreenPosition );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			e.Accepted = true;

			if ( e.MiddleMouseButton && LocalRect.IsInside( e.LocalPosition ) && Dock.Has( Feature.Closable ) )
			{
				Dock.CloseDockWidget();
				return;
			}

			if ( !e.LeftMouseButton || _pressed is null ) return;
			_pressed = null;

			if ( DockDrag.Current is { } drag ) drag.Drop( e.ScreenPosition );
			else if ( LocalRect.IsInside( e.LocalPosition ) ) Manager.ClickPinned( Pinned );
		}

		internal override void OnMouseLost()
		{
			_pressed = null;
			DockDrag.Current?.Cancel();
		}

		protected override void OnContextMenu( ContextMenuEvent e )
		{
			e.Accepted = true;

			CreateMenu( Manager, Pinned ).Open( this, e.ScreenPosition );
		}

		protected override void OnPaint()
		{
			var side = _bar._side;
			var rect = LocalRect;

			Paint.ClearPen();
			Paint.SetBrush( Color.Lerp( Theme.Highlight, Theme.Primary, _bar._container.Expanded == Pinned ? 1 : Paint.HoverAmount ) );
			Paint.DrawRect( side switch
			{
				Side.LeftAutoHideArea => rect with { Width = BorderSize },
				Side.RightAutoHideArea => rect with { Left = rect.Right - BorderSize },
				Side.TopAutoHideArea => rect with { Height = BorderSize },
				_ => rect with { Top = rect.Bottom - BorderSize }
			} );

			rect = side switch
			{
				Side.LeftAutoHideArea => rect.Shrink( BorderSize, 0, 0, 0 ),
				Side.RightAutoHideArea => rect.Shrink( 0, 0, BorderSize, 0 ),
				Side.TopAutoHideArea => rect.Shrink( 0, BorderSize, 0, 0 ),
				_ => rect.Shrink( 0, 0, 0, BorderSize )
			};

			// Down the sides it reads from top to bottom
			if ( side.IsSideways() )
			{
				Paint.Rotate( 90, rect.Center );
				rect = new Rect( rect.Center - new Vector2( rect.Height, rect.Width ) * 0.5f, new Vector2( rect.Height, rect.Width ) );
			}

			Paint.SetPen( Color.Lerp( Theme.TextLight, Theme.Text, Paint.HoverAmount ) );
			rect = rect.Shrink( Spare, 0, 0, 0 );

			if ( HasIcon )
			{
				Paint.DrawIcon( rect with { Width = IconSize }, Dock.Icon, IconSize );
				rect.Left += IconSize + Spare;
			}

			Paint.SetDefaultFont( weight: 500 );
			Paint.DrawText( rect, Dock.WindowTitle, TextFlag.LeftCenter | TextFlag.SingleLine | TextFlag.DontClip );

			if ( side.IsSideways() ) Paint.ResetTransform();
		}
	}
}
