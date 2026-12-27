using Sandbox.UI.Construct;
using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

[StyleSheet.Inline( "animation-controls", """
	.animation-choice, .animation-action, .animation-add {
		align-items: center; height: 24px; padding: 0 5px;
		border-radius: 4px; flex-shrink: 0; color: #d2d5dc;
	}
	.animation-choice {
		flex-direction: row-reverse; justify-content: space-between; flex-shrink: 1;
		background-color: #17181b; gap: 4px;
	}
	.animation-choice > .button-right-column { min-width: 0; flex-shrink: 1; }
	.animation-choice .button-text {
		flex-shrink: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
	}
	ControlSheet > .body > .controlgroup { padding: 2px 4px; }
	ControlSheet > .body > .controlgroup > .header { margin: 0; min-height: 28px; }
	ControlSheet > .body > .controlgroup.titled > .body { margin: 2px 0 6px; }
	ControlSheet .controlgroup > .body { gap: 4px; }
	ControlSheet .controlgroup > .header > .lead { flex-shrink: 1; min-width: 0; }
	ControlSheet ControlSheetRow:not( .wide ) { flex-wrap: wrap; }
	ControlSheet ControlSheetRow:not( .wide ) > .right { min-width: 120px; }
	ControlSheet ControlSheetRow:not( .wide ) > .left { width: 38%; min-width: 112px; max-width: 150px; }
	ControlSheet ControlSheetRow:not( .wide ) > .left > .title { white-space: normal; text-overflow: clip; }
	AssetPathControl > .name { flex-shrink: 0; max-width: 65%; }
	AssetPathControl > .path { flex-grow: 1; flex-basis: 0px; }
	Preview > .toolbar, ClipEventTimeline .toolbar, ParameterList > .toolbar, ClipList > .toolbar {
		gap: 2px; padding: 3px 4px;
	}
	Preview > .toolbar > .button { padding: 0 3px; }
	ClipEventTimeline .toolbar > .button,
	ParameterList > .toolbar > .button, ClipList > .toolbar > .button { padding: 0 4px; }
	Preview > .toolbar > .button > .icon { font-size: 16px; }
	Preview > .toolbar > .toolbar-separator { margin: 0 2px; }
	ParameterList > TextEntry, ClipList > TextEntry, FloatChannels > TextEntry { margin: 6px; }
	MaskWeights > .toolbar, VariationEditor .toolbar { padding: 5px 6px; }
	ParameterList .slidercontrol > .prefix-chip { display: none; }
	ParameterList .slidercontrol.property > .entry { width: 44px; }
	ParameterList .slidercontrol > .entry > numberentry { width: 100%; }
	ParameterList .tree-label, MaskWeights .tree-label { text-overflow: ellipsis; white-space: nowrap; margin-right: 4px; }
	Preview > .model-picker, AnimationPreviewModelPicker { padding: 3px 6px; flex-shrink: 0; }
	.animation-list-row { gap: 4px; }
	.animation-list-row > ReorderHandle { color: #888e98; width: 16px; }
	.animation-action { width: 24px; justify-content: center; color: #a8adb6; }
	.animation-add { align-self: flex-start; gap: 4px; color: #9dbcf4; }
	.animation-choice:hover, .animation-action:hover, .animation-add:hover { background-color: #ffffff12; color: white; }
	.animation-section { border-top: 1px solid #ffffff12; margin-top: 6px; }
	.animation-section > .label { font-size: 11px; font-weight: bold; color: #bfc4cc; text-transform: uppercase; }
	""" )]
public abstract class AnimationPanel : Panel
{
	protected readonly PanelWindow Host;
	protected readonly UI.MenuBar Menus;

	protected AnimationPanel( string title, string icon, Vector2 size, Vector2 minimum )
	{
		Host = new PanelWindow( title, size, null, borderless: true ) { MinSize = minimum };
		Parent = Host.Root;
		StyleSheet.Load( "/styles/editor.scss" );
		AddClass( "editor-window" );
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexGrow = 1;
		Style.MinWidth = 0;
		AcceptsFocus = true;
		Menus = AddChild( new PanelWindowTitleBar( Host ) { Icon = icon } ).MenuBar;
	}
}

public abstract class AnimationWindow : AnimationPanel
{
	private readonly string _key;
	private UI.Popup _confirmation;
	private readonly Dictionary<string, DockItem> slots = new();
	protected DockHost Docks { get; private set; }
	private PanelDockWindows desktop;

	protected AnimationWindow( string title, string key, string icon )
		: base( title, icon, EditorCookie.Get( key + ".Size", new Vector2( 1400, 900 ) ), new( 800, 500 ) )
	{
		_key = key;
		Host.MoveToCenter();
		Host.OnCloseRequested = () =>
		{
			if ( !CanCloseWindow() ) return false;
			EditorCookie.Set( _key + ".Layout", desktop.State );
			EditorCookie.Set( _key + ".Size", Host.Size );
			return true;
		};
	}

	protected abstract bool CanCloseWindow();
	protected abstract void RegisterDocks();
	protected abstract void ArrangeDocks();

	protected void BuildDocks()
	{
		Docks = AddChild<DockHost>();
		Docks.AddClass( "editor-dock-workspace" );
		Docks.Style.FlexGrow = 1;
		Docks.Style.MinHeight = 0;
		desktop = new PanelDockWindows( Docks )
		{
			ConfigureWindow = root =>
			{
				root.StyleSheet.Load( "/styles/editor.scss" );
				root.AddClass( "editor-window" );
			}
		};

		RegisterDocks();
		DefaultLayout();
		if ( EditorCookie.Get( _key + ".Layout", "" ) is { Length: > 0 } layout && !desktop.RestoreState( layout ) )
			DefaultLayout();

		Menus.AddMenu( "View" ).AboutToShow += PopulateViewMenu;
		Host.Focus();
	}

	protected Panel Register( string name, string icon, bool canClose = true )
	{
		var slot = new Panel();
		slot.Style.FlexDirection = FlexDirection.Column;
		slot.Style.MinWidth = slot.Style.MinHeight = 0;
		slot.Style.FlexGrow = 1;
		slots.Add( name, Docks.Register( name, name, slot, canClose, icon ) );
		return slot;
	}

	private void DefaultLayout()
	{
		desktop.DockAll();
		ArrangeDocks();
	}

	internal void Attach( string name, Panel content )
	{
		content.Style.FlexGrow = 1;
		content.Style.MinHeight = 0;
		slots[name].Content.AddChild( content );
	}

	private DockHost HostFor( string name ) => slots[name].Content.Ancestors.OfType<DockHost>().FirstOrDefault() ?? Docks;

	internal void ShowDock( string name )
	{
		var owner = HostFor( name );
		if ( !owner.IsOpen( name ) )
			owner.Dock( name, position: DockPosition.Right, fraction: 0.25f );
		owner.Activate( name );
	}

	private void PopulateViewMenu( UI.Menu menu )
	{
		menu.Clear();
		menu.AddOption( "Restore Default Layout", "restart_alt", DefaultLayout );
		menu.AddSeparator();
		foreach ( var (name, item) in slots )
		{
			if ( !item.CanClose ) continue;
			var option = menu.AddOption( name, item.Icon );
			option.Checkable = true;
			option.Checked = HostFor( name ).IsOpen( name );
			option.Toggled = show =>
			{
				if ( show ) ShowDock( name );
				else HostFor( name ).Close( name );
			};
		}
	}

	private sealed class SavePrompt( AnimationWindow window, Panel owner ) : AnimationPopup( owner, 350, PositionMode.BelowLeft )
	{
		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			AnchorRect = new Rect( window.Box.Rect.Center - rect.Size * 0.5f, Vector2.Zero );
			PopupSourceOffset = 0;
		}
	}

	protected bool AskSave( Panel owner, string name, Func<Task<bool>> save, Action finish )
	{
		if ( _confirmation is { IsValid: true, IsDeleting: false } ) return false;
		var popup = _confirmation = new SavePrompt( this, owner );
		popup.Style.Padding = 14;
		popup.Add.Label( $"Save changes to {name}?" );
		var actions = popup.Add.Panel();
		actions.Style.MarginTop = 12;
		actions.Style.ColumnGap = 6;
		actions.AddChild( new UI.Button( "Discard", null, "flatbutton", Finish ) );
		actions.Add.Panel().Style.FlexGrow = 1;
		actions.AddChild( new UI.Button( "Cancel", null, "flatbutton", () => popup.Delete() ) );
		actions.AddChild( new UI.Button( "Save", "save", "primarybutton", async () =>
		{
			popup.Delete();
			_confirmation = null;
			if ( await save() && IsValid ) finish();
		} ) );
		return false;

		void Finish()
		{
			if ( !IsValid || !popup.IsValid ) return;
			popup.Delete();
			_confirmation = null;
			finish();
		}
	}

	public override void OnDeleted()
	{
		desktop?.Dispose();
		base.OnDeleted();
	}
}
