using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// An engine <see cref="Sandbox.UI.Panel"/> inside an editor widget: a tool's sidebar or a component's inspector built from
/// the same panels a <see cref="PanelWindow"/> holds.
/// </summary>
public class PanelWidget : Widget
{
	readonly PanelHost _host;
	readonly bool _fitHeight;

	/// <summary>The panel it shows.</summary>
	public Sandbox.UI.Panel Panel { get; }

	/// <param name="parent">The widget it goes in.</param>
	/// <param name="panel">What it shows. It's deleted with the widget.</param>
	/// <param name="styleSheet">Styles for the panel and the menus it opens, which are beside it and not inside it.</param>
	/// <param name="fitHeight">Be as tall as the panel, for a scroll area to scroll. Otherwise the panel fills the widget.</param>
	public PanelWidget( Widget parent, Sandbox.UI.Panel panel, string styleSheet = "/styles/editor.scss", bool fitHeight = false ) : base( parent )
	{
		_fitHeight = fitHeight;
		Panel = panel;
		Layout = Layout.Column();

		_host = Layout.Add( new PanelHost( this ) { BackgroundColor = Theme.WidgetBackground, OnPreFrame = FollowPanel }, 1 );
		_host.Surface.Root.StyleSheet.Load( styleSheet );
		_host.Surface.Root.Style.FlexDirection = FlexDirection.Column;
		_host.Surface.Root.AddChild( panel );

		// Its own height, whatever the widget's is now
		if ( fitHeight ) panel.Style.FlexShrink = 0;
		else panel.Style.Height = Length.Percent( 100 );

		if ( fitHeight ) FixedHeight = 100;
	}

	void FollowPanel()
	{
		if ( !_fitHeight ) return;

		var height = MathF.Ceiling( Panel.Box.Rect.Height / Math.Max( 0.01f, DpiScale ) );
		if ( height <= 1 || MathF.Abs( height - FixedHeight ) <= 0.5f ) return;

		FixedHeight = height;
	}

	sealed class PanelHost : PanelSurfaceWidget
	{
		readonly PanelWidget _owner;

		public PanelHost( PanelWidget owner ) : base( owner ) => _owner = owner;

		protected override void OnMouseWheel( WheelEvent e )
		{
			// As tall as its panel, it has nothing to scroll itself: the scroll area around it does, unless a menu is open
			if ( !_owner._fitHeight || Surface.Root.Children.OfType<Popup>().Any() )
			{
				base.OnMouseWheel( e );
				return;
			}

			for ( var parent = _owner.Parent; parent is not null; parent = parent.Parent )
			{
				if ( parent is not ScrollArea area ) continue;

				var bar = area.VerticalScrollbar;
				bar.Value = Math.Clamp( bar.Value - (int)MathF.Round( e.Delta / 120f * bar.SingleStep * 3 ), bar.Minimum, bar.Maximum );
				e.Accept();
				return;
			}

			e.Ignore();
		}
	}
}
