using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal sealed class ModelDocDialog : Panel
{
	public const string HostClass = "modeldoc-root";

	private readonly Panel _buttons;
	private readonly Action _cancelled;
	private PanelButton _default;
	private bool _closed;

	public Panel Body { get; }

	public ModelDocDialog( Panel owner, string title, Action cancelled = null )
		: base( ModelDocNodeUi.Host( owner ) )
	{
		_cancelled = cancelled;
		AddClass( "modeldoc-dialog-overlay" );
		AcceptsFocus = true;

		var dialog = Add.Panel( "modeldoc-dialog" );
		dialog.Add.Label( title, "dialog-title" );
		Body = dialog.Add.Panel( "dialog-body" );
		_buttons = dialog.Add.Panel( "dialog-buttons" );
		Focus();
	}

	// Actions that return false keep the dialog open
	public PanelButton AddButton( string text, string icon, Func<bool> action, bool isDefault = false )
	{
		var button = _buttons.AddChild( new PanelButton( text, icon, () =>
		{
			if ( action?.Invoke() != false )
				Close();
		} ) );

		if ( isDefault )
		{
			_default = button;
			button.AddClass( "primarybutton" );
		}

		return button;
	}

	public PanelButton AddButton( string text, string icon, Action action, bool isDefault = false ) =>
		AddButton( text, icon, () => { action?.Invoke(); return true; }, isDefault );

	public void AddCancel( string text = "Cancel" ) => AddButton( text, null, Cancel );

	public void Cancel()
	{
		if ( _closed )
			return;

		Close();
		_cancelled?.Invoke();
	}

	public void Close()
	{
		if ( _closed )
			return;

		_closed = true;
		Delete( true );
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" )
		{
			Cancel();
			e.StopPropagation = true;
			return;
		}

		if ( e.Button is "enter" or "pad_enter" && _default is { IsValid: true, Disabled: false } )
		{
			_default.Click();
			e.StopPropagation = true;
			return;
		}

		base.OnButtonTyped( e );
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		// A click outside the dialog dismisses it, like a popup
		if ( e.Target == this )
			Cancel();
	}

	public static ModelDocDialog Confirm( Panel owner, string title, string message, string cancel, params (string Text, Action Action)[] choices )
	{
		var dialog = new ModelDocDialog( owner, title );
		dialog.Body.Add.Label( message, "dialog-message" );
		dialog.AddCancel( cancel );

		for ( var i = 0; i < choices.Length; i++ )
			dialog.AddButton( choices[i].Text, null, choices[i].Action, isDefault: i == choices.Length - 1 );

		return dialog;
	}

	public static ModelDocDialog AskString( Panel owner, string title, string label, string value, string confirm, Action<string> done )
	{
		var dialog = new ModelDocDialog( owner, title );
		var row = dialog.Body.Add.Panel( "dialog-field" );
		row.AddChild( new PanelLabel( label ) );
		var entry = row.AddChild( new TextEntry { Text = value ?? "" } );
		entry.AddClass( "grow" );
		entry.Focus();
		entry.AddEventListener( "onsubmit", () =>
		{
			dialog.Close();
			done( entry.Text );
		} );

		dialog.AddCancel();
		dialog.AddButton( confirm, null, () => done( entry.Text ), isDefault: true );
		return dialog;
	}

	public static Sandbox.UI.Menu ContextMenu( Panel source, Action<Sandbox.UI.Menu> build, Popup.PositionMode position = Popup.PositionMode.UnderMouse )
	{
		var menu = new Sandbox.UI.Menu();
		build( menu );
		menu.Closed += _ => menu.Delete( true );
		menu.Open( source, position );
		return menu;
	}
}
