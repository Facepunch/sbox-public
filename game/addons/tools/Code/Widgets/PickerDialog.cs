using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;

namespace Editor;

/// <summary>
/// The dialog, search field and dismissal behavior shared by editor panel pickers.
/// </summary>
public abstract class PickerDialog : Panel
{
	protected Panel Dialog { get; }

	protected PickerDialog( Panel parent, string title ) : base( parent )
	{
		StyleSheet.Load( "/styles/searchpicker.scss" );
		AddClass( "search-picker" );
		Dialog = Add.Panel( "picker-dialog" );
		var header = Dialog.Add.Panel( "picker-header" );
		header.Add.Label( title, "picker-title" );
		var close = header.AddChild( new PanelButton( null, "close", "iconbutton compact", () => Delete( true ) ) );
		close.Tooltip = "Close (Esc)";
		var search = Dialog.AddChild( new SearchField( this ) );
		search.Placeholder = "Search";
		search.OnTextEdited = Filter;
		search.Focus();
	}

	protected abstract void Filter( string query );
	protected abstract bool HandleSearchKey( ButtonEvent e );

	/// <summary>
	/// Closes the picker when Escape is pressed in its results.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" )
		{
			Delete( true );
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}

	sealed class SearchField( PickerDialog picker ) : Sandbox.UI.TextEntry
	{
		/// <summary>
		/// Allows navigation of the results while typing in the search field.
		/// </summary>
		public override void OnButtonTyped( ButtonEvent e )
		{
			if ( e.Button == "escape" )
			{
				picker.OnButtonTyped( e );
				return;
			}
			if ( picker.HandleSearchKey( e ) )
			{
				e.StopPropagation = true;
				return;
			}
			base.OnButtonTyped( e );
		}
	}
}
