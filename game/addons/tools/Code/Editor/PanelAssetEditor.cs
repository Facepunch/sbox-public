using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor;

/// <summary>Common window chrome and dock persistence for single-document panel editors.</summary>
public abstract class PanelAssetEditor : Panel, IAssetEditor
{
	protected readonly PanelWindow Host;
	protected readonly UI.MenuBar Menus;
	protected readonly UI.Toolbar Tools;
	protected readonly UI.StatusBar Status;
	private readonly DockHost docks;
	private readonly PanelDockWindows windows;
	private readonly List<DockHost> floating = [];
	private readonly string cookie;
	private readonly List<(DockItem Item, DockPosition Position, float Fraction, string Anchor)> layout = [];
	private string defaultLayout;
	private string assetKey;

	public virtual bool CanOpenMultipleAssets => false;
	public abstract void AssetOpen( Asset asset );
	public virtual void SelectMember( string memberName ) { }

	protected PanelAssetEditor( string title, string icon, Vector2 size )
	{
		cookie = GetType().FullName;
		Host = new PanelWindow( title, EditorCookie.Get( cookie + ".Size", size ), null, borderless: true )
		{
			MinSize = new( 720, 460 ),
			OnCloseRequested = () =>
			{
				EditorCookie.Set( cookie + ".Size", Host.Size );
				return CanClose();
			}
		};
		Parent = Host.Root;
		StyleWindow( this );
		AcceptsFocus = true;
		Menus = AddChild( new PanelWindowTitleBar( Host ) { Icon = icon } ).MenuBar;
		Tools = AddChild<UI.Toolbar>();
		docks = AddChild<DockHost>();
		docks.AddClass( "editor-dock-workspace" );
		windows = new PanelDockWindows( docks ) { ConfigureWindow = SetupFloating };
		Status = AddChild<UI.StatusBar>();
		EditorEvent.Register( this );
	}

	private static void StyleWindow( Panel panel )
	{
		panel.StyleSheet.Load( "/styles/asseteditor.scss" );
		panel.AddClass( "editor-window asset-editor" );
		panel.Style.FlexDirection = FlexDirection.Column;
	}

	private void SetupFloating( RootPanel root )
	{
		StyleWindow( root );
		var host = root.Children.OfType<DockHost>().Single();
		var shortcuts = root.AddChild( new ShortcutHost( this ) );
		shortcuts.Style.FlexGrow = 1;
		host.Parent = shortcuts;
		floating.Add( host );
	}

	// Once a dock leaves the main window its input bubbles through a different root.
	private sealed class ShortcutHost( PanelAssetEditor owner ) : Panel
	{
		public override void OnButtonTyped( ButtonEvent e ) => owner.OnButtonTyped( e );
	}

	protected void AddDock( string title, string icon, Panel content, DockPosition position = DockPosition.Center,
		float fraction = 0.5f, string relativeTo = null )
	{
		var item = docks.Register( title, title, content, icon: icon );
		layout.Add( (item, position, fraction, relativeTo) );
		docks.Dock( title, relativeTo, position, fraction );
	}

	protected void ShowEditor()
	{
		Menus.AddMenu( "View" ).AboutToShow += BuildViewMenu;
		defaultLayout = windows.State;
		if ( EditorCookie.Get( cookie + ".Layout", "" ) is { Length: > 0 } saved )
			windows.RestoreState( saved );

		Host.MoveToCenter();
		Host.Focus();
		Focus();
	}

	protected virtual void ExtendViewMenu( UI.Menu menu ) { }

	private void BuildViewMenu( UI.Menu menu )
	{
		menu.Clear();
		ExtendViewMenu( menu );
		menu.AddOption( "Reset Layout", "settings_backup_restore", () => windows.RestoreState( defaultLayout ) );
		menu.AddSeparator();
		floating.RemoveAll( host => !host.IsValid );
		foreach ( var (item, position, fraction, anchor) in layout )
		{
			var id = item.Id;
			var host = floating.FirstOrDefault( h => h.Find( id ) != null ) ?? docks;
			var option = menu.AddOption( item.Title, open =>
			{
				if ( open ) host.Dock( id, anchor != null && host.IsOpen( anchor ) ? anchor : null, position, fraction );
				else host.Close( id );
			} );
			option.Checked = host.IsOpen( id );
		}
	}

	protected void TrackAsset( Asset asset )
	{
		var editors = IAssetEditor.OpenSingleEditors;
		if ( assetKey != null && editors.GetValueOrDefault( assetKey ) == this )
			editors.Remove( assetKey );
		assetKey = asset?.AbsolutePath ?? asset?.Name;
		if ( assetKey != null ) editors[assetKey] = this;
	}

	protected virtual bool CanClose() => true;

	public override void OnDeleted()
	{
		TrackAsset( null );
		EditorEvent.Unregister( this );
		EditorCookie.Set( cookie + ".Layout", windows.State );
		windows.Dispose();
		base.OnDeleted();
	}

	/// <summary>Split the panel control sheet at the object's declared section headers.</summary>
	internal static void AddProperties( Panel parent, SerializedObject obj )
	{
		List<SerializedProperty> group = [];
		foreach ( var property in obj )
		{
			if ( property.TryGetAttribute( out HeaderAttribute header ) )
			{
				if ( group.Count > 0 ) parent.AddChild( new UI.ControlSheet { Target = group } );
				group = [];
				parent.Add.Label( header.Title, "asset-section" );
			}
			group.Add( property );
		}
		if ( group.Count > 0 ) parent.AddChild( new UI.ControlSheet { Target = group } );
	}

	internal static void ContextMenu( Panel owner, Action<UI.Menu> populate )
	{
		var menu = new UI.Menu();
		populate( menu );
		menu.Closed += _ => menu.Delete( true );
		menu.Open( owner, Popup.PositionMode.UnderMouse );
	}
}
