using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// A <see cref="MaterialSheet"/> in a widget, for the inspector: the material asset's own, or a renderer's material
/// slot opened in place. Its height follows the sheet's, so the inspector scrolls it with everything else. Ctrl+S saves;
/// Ctrl+Z and Ctrl+Y undo and redo while it has focus and no text is being typed. Each drag of a control
/// is one undo step.
/// </summary>
public class MaterialSheetWidget : Widget
{
	/// <summary>What it edits; null when the asset isn't an editable material.</summary>
	public MaterialSession Session { get; }

	/// <summary>Show the sheet's bar (<see cref="MaterialSheet.ShowsBar"/>); off where the host's toolbar has undo and the rest.</summary>
	public bool ShowsBar
	{
		get => _sheet?.ShowsBar ?? false;
		set { if ( _sheet is not null ) _sheet.ShowsBar = value; }
	}

	/// <summary>Offer Save and Revert in the sheet's bar (<see cref="MaterialSheet.ShowsSave"/>); off where the host has its own Save.</summary>
	public bool ShowsSave
	{
		get => _sheet?.ShowsSave ?? false;
		set { if ( _sheet is not null ) _sheet.ShowsSave = value; }
	}

	/// <summary>Offer the sheet's Textures view (<see cref="MaterialSheet.ShowsPacks"/>).</summary>
	public bool ShowsPacks
	{
		get => _sheet?.ShowsPacks ?? false;
		set { if ( _sheet is not null ) _sheet.ShowsPacks = value; }
	}

	/// <summary>
	/// Panels take no pointer events unless a stylesheet says so, and the controls leave that to a theme the surface
	/// doesn't load: without this nothing in the sheet, or in the menus and drop-down lists it opens (they go in the
	/// surface's root), can be hovered or clicked.
	/// </summary>
	const string RootStyles = """
		.switchcontrol, .dropdown, .button, .textentry, .colorswatch, .menu, ControlSheetGroupHeader, AssetPathControl { pointer-events: all; }
		.button.disabled, .menu.disabled, .menu.separator { pointer-events: none; }

		// The list a drop-down opens, which goes in the root rather than the sheet
		.dropdown-popup.popup-panel
		{
			flex-direction: column;
			max-height: 300px;
			overflow: scroll;
			padding: 0px;
			font-family: Inter;
			background-color: #1e1e1e;
			border: 1px solid #3a3a3a;
			border-radius: 0px;
			box-shadow: none;

			> .button
			{
				flex-shrink: 0;
				height: 22px;
				padding: 0px 8px;
				align-items: center;
				border-radius: 0px;
				background-color: transparent;
				color: #d6d6d6;
				font-family: Inter;
				font-size: 12px;
				font-weight: 400;
				text-align: left;
				cursor: pointer;

				.button-label { font-family: Inter; font-size: 12px; font-weight: 400; }

				&:hover { background-color: #ffffff12; color: #ffffff; }
				&.active { background-color: #3a3a3a; color: #ffffff; }
			}
		}
		""";

	readonly SheetSurface _surface;
	readonly MaterialSheet _sheet;
	readonly bool _fitHeight;

	/// <param name="parent">The widget it goes in.</param>
	/// <param name="asset">The material to edit.</param>
	/// <param name="fitHeight">Size to the sheet, for a scrolling inspector; otherwise it fills what it's given and scrolls itself.</param>
	public MaterialSheetWidget( Widget parent, Asset asset, bool fitHeight = true ) : base( parent )
	{
		_fitHeight = fitHeight;
		Layout = Layout.Column();
		Session = MaterialSession.Open( asset );

		if ( Session is null )
		{
			var label = Layout.Add( new Label( "This material can't be edited here: it has no source file, or it's a cloud asset.", this ) );
			label.WordWrap = true;
			return;
		}

		_surface = Layout.Add( new SheetSurface( this ), 1 );
		_surface.BackgroundColor = Theme.WidgetBackground;
		_surface.OnPreFrame = PreFrame;

		_sheet = new MaterialSheet( Session );
		_surface.Surface.Root.StyleSheet.Parse( RootStyles );
		_surface.Surface.Root.Style.FlexDirection = FlexDirection.Column;
		_surface.Surface.Root.AddChild( _sheet );
		if ( fitHeight )
		{
			// Its own height, whatever the widget's is now: the widget follows it
			_sheet.Style.FlexShrink = 0;
		}
		else
		{
			// The bar stays put and the properties scroll under it
			_sheet.Style.Height = Length.Percent( 100 );
			_sheet.Scrolls = true;
		}

		MinimumHeight = 64;
		if ( fitHeight ) FixedHeight = 200;
	}

	public override void OnDestroyed()
	{
		base.OnDestroyed();
		Session?.Release();
	}

	void PreFrame()
	{
		if ( !_fitHeight || _sheet is null ) return;

		// The sheet lays out at its own height: the widget follows it (in widget units, not pixels)
		var height = MathF.Ceiling( _sheet.Box.Rect.Height / Math.Max( 0.01f, _surface.DpiScale ) );
		if ( height > 1 && MathF.Abs( height - FixedHeight ) > 0.5f ) FixedHeight = height;
	}

	/// <summary>The surface, with the sheet's keys and the end of each drag.</summary>
	sealed class SheetSurface : PanelSurfaceWidget
	{
		readonly MaterialSheetWidget _owner;

		public SheetSurface( MaterialSheetWidget owner ) : base( owner )
		{
			_owner = owner;
		}

		protected override void OnMouseWheel( WheelEvent e )
		{
			// Sized to the sheet, it has nothing to scroll: the wheel scrolls the scroll area around it, unless a popup (a
			// drop-down's list) is open to take it
			if ( _owner._fitHeight && !Surface.Root.Children.OfType<Popup>().Any() )
			{
				for ( var parent = _owner.Parent; parent is not null; parent = parent.Parent )
				{
					if ( parent is not ScrollArea area ) continue;

					var bar = area.VerticalScrollbar;
					bar.Value = Math.Clamp( bar.Value - (int)MathF.Round( e.Delta / 120f * bar.SingleStep * 3 ), bar.Minimum, bar.Maximum );
					e.Accept();
					return;
				}

				e.Ignore();
				return;
			}

			base.OnMouseWheel( e );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			base.OnMouseReleased( e );

			// A drag ended: whatever it changed is one undo step
			_owner.Session?.EndUndoGroup();
		}

		protected override void OnKeyPress( KeyEvent e )
		{
			if ( _owner.Session is { } saving && e.HasCtrl && e.Key == KeyCode.S )
			{
				if ( saving.IsDirty ) saving.Save();
				e.Accepted = true;
				return;
			}
			if ( _owner.Session is { } session && e.HasCtrl && Surface.Focus is not TextEntry )
			{
				switch ( e.Key )
				{
					case KeyCode.Z when e.HasShift: session.Redo(); e.Accepted = true; return;
					case KeyCode.Z: session.Undo(); e.Accepted = true; return;
					case KeyCode.Y: session.Redo(); e.Accepted = true; return;
				}
			}

			base.OnKeyPress( e );
		}
	}
}
