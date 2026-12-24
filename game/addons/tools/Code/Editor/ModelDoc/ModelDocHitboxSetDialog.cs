using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal static class ModelDocHitboxSetDialog
{
	public static void Show( Panel owner, IReadOnlyList<string> existingSets, Action<string> accepted )
	{
		var dialog = new ModelDocDialog( owner, "Add To Set" );
		var row = dialog.Body.Add.Panel( "dialog-field" );
		row.Add.Label( "Hitbox set" );
		var name = row.AddChild( new TextEntry { Placeholder = "Set name", Text = existingSets.FirstOrDefault() ?? "default" } );

		if ( existingSets.Count > 0 )
		{
			var existing = dialog.Body.Add.Panel( "hitbox-sets" );
			existing.Add.Label( "Existing sets", "dialog-message" );
			foreach ( var set in existingSets )
				existing.AddChild( new PanelButton( set, null, "flatbutton", () => name.Text = set ) );
		}

		dialog.AddCancel();
		dialog.AddButton( "Add", "add", () =>
		{
			var text = name.Text?.Trim();
			if ( string.IsNullOrWhiteSpace( text ) )
				return false;

			accepted( text );
			return true;
		}, isDefault: true );

		name.Focus();
	}
}
