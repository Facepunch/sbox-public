using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal class AnimationPopup : UI.Popup
{
	public AnimationPopup( Panel owner, int width, PositionMode position = PositionMode.UnderMouse, Rect? anchor = null )
	{
		AnchorRect = anchor;
		SetPositioning( owner, position, 4 );
		RemoveClass( "popup-panel" );
		AddClass( "editor-window" );
		Style.Width = width;
		Style.Height = Length.Auto;
		Style.FlexDirection = FlexDirection.Column;
		CloseWhenParentIsHidden = true;
	}
}

internal static class Prompt
{
	private sealed class NameEntry : UI.TextEntry
	{
		internal void SelectAll() => Label.SetSelection( 0, TextLength );
	}

	internal static void Confirm( Panel owner, string message, string action, Action accept )
		=> Show( owner, message, action, null, _ => accept() );

	internal static void Name( Panel owner, string message, string action, string initial, Action<string> accept )
		=> Show( owner, message, action, initial ?? "", accept );

	private static void Show( Panel owner, string message, string action, string initial, Action<string> accept )
	{
		var popup = new AnimationPopup( owner, 340 );
		popup.Style.Padding = 12;
		popup.Style.RowGap = 8;
		popup.Add.Label( message );
		NameEntry entry = null;
		if ( initial != null )
		{
			entry = popup.AddChild( new NameEntry { Text = initial } );
			entry.AddEventListener( "onsubmit", Submit );
			entry.AddEventListener( "oncancel", () => popup.Delete() );
			entry.Focus();
			entry.SelectAll();
		}
		var actions = popup.Add.Panel();
		actions.Style.ColumnGap = 6;
		actions.Style.JustifyContent = Justify.FlexEnd;
		actions.AddChild( new UI.Button( "Cancel", null, "flatbutton", () => popup.Delete() ) );
		actions.AddChild( new UI.Button( action, null, "primarybutton", Submit ) );

		void Submit()
		{
			if ( !owner.IsValid || popup.IsDeleting ) return;
			var text = entry?.Text?.Trim();
			if ( entry != null && string.IsNullOrEmpty( text ) ) return;
			popup.Delete();
			accept( text );
		}
	}
}
