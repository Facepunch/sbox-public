using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

[StyleSheet.Inline( "animation-breadcrumb", """
	BreadcrumbBar > .button {
		width: 28px; padding: 0; justify-content: center;
	}
	BreadcrumbBar {
		align-items: center; flex-grow: 1; flex-shrink: 1; flex-basis: 0px;
		min-width: 28px; overflow: hidden;
	}
	BreadcrumbBar > .crumb { align-items: center; flex-shrink: 0; }
	BreadcrumbBar .crumb > .button { flex-grow: 1; min-width: 0px; padding: 0 6px; }
	BreadcrumbBar .crumb > .button > .icon { flex-shrink: 0; }
	BreadcrumbBar .button-right-column { flex-grow: 1; flex-shrink: 1; min-width: 0px; }
	BreadcrumbBar .button-text { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
	""" )]
internal sealed class BreadcrumbBar : Panel
{
	internal record Item( string Title, string Icon, Color? Tint, Action Navigate );

	private readonly List<(Item Item, Panel Panel, float Width)> _crumbs = new();
	private UI.Button _more;
	private float _width, _menuWidth;
	private int _first;

	public void SetItems( IEnumerable<Item> items )
	{
		DeleteChildren( true );
		_crumbs.Clear();
		_width = _menuWidth = 0;
		_more = AddChild( new UI.Button( "", "more_horiz", "flatbutton", ShowParents ) );
		_more.Tooltip = "Show parent graphs";
		_more.Style.FlexShrink = 0;

		foreach ( var item in items )
		{
			var crumb = Add.Panel( "crumb" );
			var button = crumb.AddChild( new UI.Button( item.Title, item.Icon, "flatbutton", item.Navigate ) );
			if ( item.Tint is {} tint && button.Children.OfType<IconPanel>().FirstOrDefault() is {} icon )
				icon.Style.FontColor = tint;

			if ( item.Navigate is not null ) crumb.Add.Icon( "chevron_right" );
			else
			{
				button.Tooltip = item.Title;
				button.Style.Cursor = "default";
			}
			_crumbs.Add( (item, crumb, 0) );
		}
	}

	private void ShowParents()
	{
		var menu = new UI.Menu();
		for ( int i = 0; i < _first; i++ )
		{
			var item = _crumbs[i].Item;
			menu.AddOption( item.Title, item.Icon, item.Navigate );
		}
		menu.Open( _more, UI.Popup.PositionMode.BelowLeft );
	}

	public override void FinalLayout( Vector2 offset )
	{
		base.FinalLayout( offset );
		var width = Box.Rect.Width * ScaleFromScreen;
		if ( width <= 0 || width == _width || _crumbs.Count == 0 ) return;

		// Measure once with every crumb visible, so resizing can restore hidden parents.
		if ( _menuWidth == 0 )
		{
			_menuWidth = _more.Box.Rect.Width * ScaleFromScreen;
			for ( int i = 0; i < _crumbs.Count; i++ )
			{
				var (item, panel, _) = _crumbs[i];
				_crumbs[i] = (item, panel, panel.Box.Rect.Width * ScaleFromScreen);
			}
		}

		_width = width;
		var total = _crumbs.Sum( x => x.Width );
		_first = 0;
		if ( total > width && _crumbs.Count > 1 )
		{
			width -= _menuWidth;
			while ( total > width && _first < _crumbs.Count - 1 )
				total -= _crumbs[_first++].Width;
		}

		_more.Style.Display = _first == 0 ? DisplayMode.None : DisplayMode.Flex;
		for ( int i = 0; i < _crumbs.Count; i++ )
			_crumbs[i].Panel.Style.Display = i < _first ? DisplayMode.None : DisplayMode.Flex;

		var current = _crumbs[^1];
		current.Panel.Style.MinWidth = Math.Clamp( width, 0, current.Width );
		current.Panel.Style.MaxWidth = Math.Max( 0, width );
	}
}
