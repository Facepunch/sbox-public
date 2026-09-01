using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

// Nothing is written until the text parses and is applied
internal sealed class ModelDocRawKv3Editor : Panel
{
	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocNode _node;
	private readonly TextEntry _text;
	private readonly PanelLabel _status;
	private readonly PanelButton _apply;
	private bool _dirty;

	public ModelDocRawKv3Editor( ModelDocPresenter presenter, ModelDocNode node )
	{
		_presenter = presenter;
		_node = node;
		AddClass( "modeldoc-raw-kv3" );

		_text = AddChild( new TextEntry { Multiline = true, Text = Serialize( node ) } );
		_text.AddClass( "kv3-text" );
		_text.OnTextEdited = _ =>
		{
			_dirty = true;
			Validate();
		};

		_status = Add.Label( "", "kv3-status" );

		var buttons = ModelDocNodeUi.Row( this, "buttons" );
		_apply = ModelDocNodeUi.Button( buttons, "Apply", "check", Apply );
		ModelDocNodeUi.Button( buttons, "Revert", "undo", Revert );

		Validate();
	}

	private static string Serialize( ModelDocNode node )
	{
		var copy = new Kv3ObjectValue();

		foreach ( var member in node.Members )
		{
			if ( member.Name == "children" )
				continue;

			copy.Members.Add( new Kv3Member( member.Name, member.Value.Clone() ) );
		}

		return Kv3TextSerializer.WriteValue( copy );
	}

	private bool TryParse( out Kv3ObjectValue value, out string error )
	{
		value = null;
		error = null;

		try
		{
			if ( Kv3TextSerializer.ParseValue( _text.Text ) is not Kv3ObjectValue parsed )
			{
				error = "The text has to be a KV3 object.";
				return false;
			}

			value = parsed;
			return true;
		}
		catch ( Exception e )
		{
			error = e.Message;
			return false;
		}
	}

	private void Validate()
	{
		var valid = TryParse( out _, out var error );

		_status.Text = valid ? "Valid KV3." : error;
		_status.SetClass( "valid", valid );
		_status.SetClass( "invalid", !valid );
		_apply.Disabled = !valid;
	}

	private void Apply()
	{
		if ( !TryParse( out var parsed, out var error ) )
		{
			_presenter.ReportStatus( error );
			return;
		}

		if ( !_presenter.SetNodeMembers( _node, parsed ) )
			return;

		_dirty = false;
		_presenter.ReportStatus( "Applied KV3 text." );
	}

	private void Revert()
	{
		_text.Text = Serialize( _node );
		Validate();
		_dirty = false;
	}

	// Leaves unapplied edits alone
	public void Refresh()
	{
		var text = Serialize( _node );
		if ( _dirty || _text.Text == text )
			return;

		_text.Text = text;
		Validate();
		_dirty = false;
	}
}
