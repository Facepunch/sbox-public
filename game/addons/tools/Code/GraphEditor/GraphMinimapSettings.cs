using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using UI = Sandbox.UI;

namespace Editor.Graphs;

/// <summary>One set of minimap controls per graph editor, shared by all its canvases.</summary>
public sealed class GraphMinimapSettings( string path )
{
	public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

	private sealed class Options
	{
		[Property, Title( "Visible" )]
		public bool ShowMinimap { get; set; }

		[Property, Title( "Position" )]
		public Corner MinimapPosition { get; set; } = Corner.BottomRight;

		[Property, Title( "Opacity (%)" ), Range( 10, 100 ), ApplyOnRelease]
		public int MinimapOpacity { get; set; } = 90;
	}

	private readonly Options options = FileSystem.ProjectSettings.ReadJsonOrDefault<Options>( path ) ?? new();
	private UI.Button button;
	private Action showPopup;
	private UI.Menu toggle;
	internal event Action<float?> Changed;
	internal bool Visible => options.ShowMinimap;
	internal Corner Position => options.MinimapPosition;
	internal int Opacity => options.MinimapOpacity;

	public void Toggle()
	{
		options.ShowMinimap = !Visible;
		Save();
	}

	private void Save()
	{
		if ( button.IsValid() ) button.Active = Visible;
		if ( toggle.IsValid() ) toggle.Checked = Visible;
		Changed?.Invoke( null );

		try
		{
			FileSystem.ProjectSettings.CreateDirectory( "Editor" );
			FileSystem.ProjectSettings.WriteJson( path, options );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Could not save {path}: {ex.Message}" );
		}
	}

	public void AddPreferences( NavigationView preferences, string title )
	{
		var properties = EditorTypeLibrary.GetSerializedObject( options );
		properties.OnPropertyChanged += _ => Save();

		var page = new Widget( preferences ) { Layout = Layout.Column() };
		page.Layout.Margin = 32;
		page.Layout.Add( new Label.Subtitle( "Minimap" ) );
		var sheet = new ControlSheet();
		sheet.AddObject( properties );
		page.Layout.Add( sheet );
		page.Layout.AddStretchCell();
		preferences.AddPage( title, "account_tree", page );
	}

	public void AddMenuItems( UI.Menu menu )
	{
		toggle = menu.AddOption( "Show Minimap", Toggle );
		toggle.Shortcut = "Alt+M";
		toggle.Checked = Visible;
		menu.AddOption( "Minimap Settings...", "tune", () => showPopup?.Invoke() );
	}

	public void AddButton( UI.Toolbar bar, Func<Panel, int, Panel> popup )
	{
		button = bar.AddButton( "", "map", Toggle );
		button.Active = Visible;
		button.Tooltip = "Toggle minimap (Alt+M). Right-click for settings.";
		showPopup = () => ShowSettings( popup( button, 292 ) );
		button.AddEventListener( "onrightclick", showPopup );
	}

	public void DetachControls()
	{
		button = null;
		toggle = null;
		showPopup = null;
	}

	private void ShowSettings( Panel popup )
	{
		var form = popup.AddChild<UI.Form>();
		form.AddClass( "minimap-settings" );
		form.StyleSheet.AddInline( """
			.minimap-settings { padding: 12px; }
			.form.minimap-settings .field-header { margin: 0 0 8px 0; }
			.minimap-settings .field > .label { width: 88px; }
			.minimap-settings .slidercontrol.property > .prefix-chip { display: none; }
			.minimap-settings .help { color: #adb3bd; font-size: 12px; margin-top: 6px; }
			""", "minimap-settings" );
		form.AddHeader( "Minimap", "map" );
		foreach ( var property in EditorTypeLibrary.GetSerializedObject( options ) )
		{
			if ( !property.HasAttribute<PropertyAttribute>() ) continue;
			property.OnChanged += _ => Save();
			var control = property.PropertyType.IsEnum
				? new UI.EnumControl { ButtonGroupOptionCount = 2, Property = property }
				: BaseControl.CreateFor( property );
			form.AddRow( property.DisplayName, control );
			if ( control is UI.SliderControl slider )
				slider.OnValueChanged = value => Changed?.Invoke( value );
		}
		form.Add.Label( "Drag the viewport to pan. Drag outside it or Shift-drag anywhere to frame an area.", "help" );
	}
}
