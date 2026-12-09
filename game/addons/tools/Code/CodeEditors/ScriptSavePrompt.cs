using Sandbox.UI.Construct;

namespace Editor.CodeEditors;

/// <summary>
/// Asks whether to save before closing a script tab or window.
/// </summary>
internal sealed class ScriptSavePrompt : Panel
{
	// garry: I don't love this
	internal ScriptSavePrompt( Panel parent, string message, Func<bool> save, Action close, Action restoreFocus ) : base( parent )
	{
		AddClass( "close-overlay" );
		var dialog = Add.Panel( "close-dialog" );
		dialog.Add.Label( message );

		void Dismiss()
		{
			Delete( true );
			restoreFocus();
		}

		var buttons = dialog.AddChild<Sandbox.UI.Toolbar>();
		buttons.AddButton( "Save", "save", () =>
		{
			Dismiss();
			if ( save() ) close();
		} ).Focus();
		buttons.AddButton( "Discard", "delete", () =>
		{
			Dismiss();
			close();
		} );
		buttons.AddButton( "Cancel", "close", Dismiss );
	}
}
