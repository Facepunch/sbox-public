using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor;

/// <summary>Modal input on the owning panel window, including floating docks.</summary>
internal sealed class AssetDialog : Panel
{
	internal Panel Body { get; }
	private readonly Panel actions;
	private UI.Button primary;

	internal AssetDialog( Panel owner, string title, string message = null ) : base( owner.FindRootPanel() )
	{
		StyleSheet.Load( "/styles/asseteditor.scss" );
		AddClass( "editor-window asset-editor asset-modal" );
		AcceptsFocus = true;
		var card = Add.Panel( "asset-dialog" );
		card.Add.Label( title, "heading" );
		Body = card.Add.Panel( "body" );
		if ( message != null ) Body.Add.Label( message, "message" );
		actions = card.Add.Panel( "actions" );
		Focus();
	}

	internal UI.Button Choice( string text, Action action = null, bool isDefault = false )
	{
		var button = actions.AddChild( new UI.Button( text, null, isDefault ? "primarybutton" : "flatbutton", () =>
		{
			if ( !IsValid || IsDeleting ) return;
			Delete( true );
			action?.Invoke();
		} ) );
		if ( isDefault ) primary = button;
		return button;
	}

	internal static void Ask( Panel owner, string title, string message, string value, string confirm, Action<string> apply )
	{
		var dialog = new AssetDialog( owner, title, message );
		var entry = dialog.Body.AddChild( new UI.TextEntry { Text = value } );
		dialog.Choice( "Cancel" );
		var button = dialog.Choice( confirm, () => apply( entry.Text.Trim() ), true );
		entry.AddEventListener( "onsubmit", () => button.Click() );
		entry.Focus();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" ) Delete( true );
		else if ( e.Button is "enter" or "pad_enter" ) primary?.Click();
		else base.OnButtonTyped( e );
		e.StopPropagation = true;
	}
}
