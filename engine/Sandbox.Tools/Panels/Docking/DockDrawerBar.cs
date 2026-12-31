using System;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// The docks pinned to the bottom of the main window as buttons in its status bar, instead of tabs in a strip of their own.
/// Clicking one slides its dock up from the bottom like a drawer, where it stays until something else is clicked or
/// something is dragged out of it.
/// </summary>
internal sealed class DockDrawerBar : Widget
{
	readonly DockManager _manager;
	readonly List<Button> _buttons = new();

	public DockDrawerBar( DockManager manager ) : base( null )
	{
		_manager = manager;
		Layout = Layout.Row();
		Layout.Spacing = 2;
		Layout.Margin = 0;

		manager.Drawers = this;
	}

	internal Widget ButtonOf( DockWidget dock ) => _buttons.Find( x => x.Pinned.Dock == dock );

	/// <summary>
	/// A dock was pinned to the bottom or taken off, or opened or closed.
	/// </summary>
	public void OnPinnedChanged()
	{
		var container = _manager.Main;

		foreach ( var button in _buttons.Where( x => !container.Pinned.Contains( x.Pinned ) ).ToArray() )
		{
			_buttons.Remove( button );
			button.Destroy();
		}

		foreach ( var pinned in container.Pinned )
		{
			if ( pinned.Side != Side.BottomAutoHideArea || _buttons.Exists( x => x.Pinned == pinned ) ) continue;

			var button = new Button( _manager, pinned );
			_buttons.Add( button );
			Layout.Add( button );
		}

		foreach ( var button in _buttons )
		{
			button.Visible = !button.Pinned.Dock.IsClosed;
			button.ToolTip = button.Pinned.Dock.TabTooltip ?? "";
			button.UpdateGeometry();
			button.Update();
		}
	}

	sealed class Button : Widget
	{
		const int IconSize = 14;
		const int Spare = 8;
		const int AfterIcon = 5;

		readonly DockManager _manager;

		public Button( DockManager manager, DockPinned pinned ) : base( null )
		{
			_manager = manager;
			Pinned = pinned;
			AcceptDrops = true;
			FixedHeight = Theme.ControlHeight;
		}

		public DockPinned Pinned { get; }
		DockWidget Dock => Pinned.Dock;

		bool HasIcon => !string.IsNullOrEmpty( Dock.Icon );

		protected override Vector2 SizeHint()
		{
			Paint.SetDefaultFont();
			return new Vector2( MathF.Ceiling( Paint.MeasureText( Dock.WindowTitle ).x ) + Spare * 2 + (HasIcon ? IconSize + AfterIcon : 0), Theme.ControlHeight );
		}

		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;
			if ( e.LeftMouseButton ) _manager.ClickPinned( Pinned );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			e.Accepted = true;
			if ( e.MiddleMouseButton && LocalRect.IsInside( e.LocalPosition ) ) Dock.CloseDockWidget();
		}

		/// <summary>
		/// Dragging something onto the button opens the drawer, to drop it in there.
		/// </summary>
		public override void OnDragHover( DragEvent e )
		{
			base.OnDragHover( e );
			Pinned.Area.Container.Expand( Pinned );
		}

		protected override void OnContextMenu( ContextMenuEvent e )
		{
			e.Accepted = true;
			DockSideBar.CreateMenu( _manager, Pinned ).Open( this, e.ScreenPosition );
		}

		protected override void OnPaint()
		{
			var open = Pinned.Area.Container.Expanded == Pinned;

			if ( open ) Theme.DrawButtonBox( LocalRect, Theme.Active );
			else Theme.DrawHover( LocalRect );

			Paint.SetPen( open ? Theme.TextSelected : Color.Lerp( Theme.TextControl, Theme.TextSelected, Paint.HoverAmount ) );
			var rect = LocalRect.Shrink( Spare, 0 );

			if ( HasIcon )
			{
				Paint.DrawIcon( rect with { Width = IconSize }, Dock.Icon, IconSize );
				rect.Left += IconSize + AfterIcon;
			}

			Paint.SetDefaultFont();
			Paint.DrawText( rect, Dock.WindowTitle, TextFlag.LeftCenter | TextFlag.SingleLine | TextFlag.DontClip );
		}
	}
}
