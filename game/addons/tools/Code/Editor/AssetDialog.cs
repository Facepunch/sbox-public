using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor;

/// <summary>Modal input on the owning panel window, including floating docks.</summary>
public sealed class AssetDialog : Panel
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

	private UI.Button AddButton( string text, Action action, bool isDefault )
	{
		var button = actions.AddChild( new UI.Button( text, null, isDefault ? "primarybutton" : "flatbutton", action ) );
		if ( isDefault ) primary = button;
		return button;
	}

	internal UI.Button Choice( string text, Action action = null, bool isDefault = false )
	{
		return AddButton( text, () =>
		{
			if ( !IsValid || IsDeleting ) return;
			Delete( true );
			action?.Invoke();
		}, isDefault );
	}

	/// <summary>Continue after discarding the changes or successfully saving the document.</summary>
	public static AssetDialog ConfirmSave( Panel owner, string name, Func<Task<bool>> save, Action finish, string saveLabel = "Save" )
	{
		var dialog = new AssetDialog( owner, "Unsaved Changes", $"Save changes to {name}?" );
		dialog.DeletionToken.Register( () =>
		{
			if ( owner.IsValid() ) owner.Focus();
		} );
		dialog.Choice( "Cancel" );
		var discard = dialog.Choice( "Discard", finish );
		dialog.AddButton( saveLabel, Save, true );
		return dialog;

		async void Save()
		{
			if ( !dialog.IsValid || dialog.IsDeleting || dialog.primary.Disabled ) return;
			dialog.primary.Disabled = discard.Disabled = true;
			try
			{
				if ( !await save() || !dialog.IsValid || dialog.IsDeleting ) return;
				dialog.Delete( true );
				finish();
			}
			finally
			{
				if ( dialog.IsValid && !dialog.IsDeleting ) dialog.primary.Disabled = discard.Disabled = false;
			}
		}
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
