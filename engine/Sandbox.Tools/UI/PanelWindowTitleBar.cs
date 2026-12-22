using Sandbox.UI;
using Sandbox.UI.Construct;

namespace Editor;

/// <summary>Title bar for a borderless <see cref="PanelWindow"/>; with an OS frame it is just the menu row.</summary>
[StyleSheet.Inline( "panelwindowtitlebar", Styles )]
public class PanelWindowTitleBar : Panel
{
	const string Styles = """
		PanelWindowTitleBar
		{
			position: relative;
			flex-shrink: 0;
			flex-direction: row;
			align-items: center;
			min-height: 35px;
		}

		PanelWindowTitleBar > .title-wrap
		{
			position: absolute;
			left: 0px;
			top: 0px;
			width: 100%;
			height: 100%;
			align-items: center;
			justify-content: center;
			pointer-events: none;
		}

		PanelWindowTitleBar > .app-icon { flex-shrink: 0; margin: 0px 6px 0px 10px; font-size: 18px; }
		PanelWindowTitleBar > .menubar { flex-shrink: 1; min-width: 0; }
		PanelWindowTitleBar > .grow { flex-grow: 1; }
		PanelWindowTitleBar > .window-button { flex-shrink: 0; align-self: stretch; width: 46px; align-items: center; justify-content: center; pointer-events: all; }
		PanelWindowTitleBar > .window-button > .icon { font-size: 15px; }
		""";

	readonly PanelWindow _window;
	readonly IconPanel _icon;
	readonly Sandbox.UI.Label _title;
	readonly IconPanel _maximize;

	public Sandbox.UI.MenuBar MenuBar { get; }

	public string Icon
	{
		get => _icon.Text;
		set
		{
			_icon.Text = value;
			_icon.Style.Display = string.IsNullOrEmpty( value ) || !_window.Borderless ? DisplayMode.None : DisplayMode.Flex;
		}
	}

	public PanelWindowTitleBar( PanelWindow window )
	{
		_window = window;

		var chrome = window.Borderless;
		SetClass( "window-drag", chrome );

		_title = Add.Panel( "title-wrap" ).Add.Label( "", "window-title" );
		_icon = Add.Icon( null, "app-icon" );
		Icon = null;

		MenuBar = AddChild( new Sandbox.UI.MenuBar() );
		MenuBar.AddClass( "window-nodrag" );

		Add.Panel( "grow" );

		if ( !chrome )
		{
			_title.Parent.Style.Display = DisplayMode.None;
			return;
		}

		WindowButton( "remove", null, window.Minimize );
		_maximize = WindowButton( "crop_square", null, window.ToggleMaximized );
		WindowButton( "close", "close", window.RequestClose );
	}

	IconPanel WindowButton( string icon, string classname, System.Action onClick )
	{
		var button = Add.Panel( "window-button window-nodrag" );
		if ( classname is not null ) button.AddClass( classname );
		button.AddEventListener( "onclick", onClick );
		return button.Add.Icon( icon );
	}

	public override void Tick()
	{
		base.Tick();

		_title.Text = _window.Title;

		if ( _maximize is not null )
			_maximize.Text = _window.IsMaximized ? "filter_none" : "crop_square";
	}
}
