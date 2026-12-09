using Sandbox.UI.Construct;
using System.Text;
using System.Text.Json;
using PanelButton = Sandbox.UI.Button;

namespace Editor.CodeEditors;

internal sealed partial class DooScriptEditor
{
	readonly List<Script.Input> eventInputs;
	readonly List<Doo.SceneInput> sceneInputs;
	readonly Panel sidebar;
	readonly Scene scene;
	int selected;
	PickerDialog picker;

	static (Scene Scene, Type ReceiverType) FindOwner( SerializedProperty property )
	{
		for ( var owner = property.Parent; owner is not null; owner = owner.ParentProperty?.Parent )
		{
			foreach ( var target in owner.Targets )
			{
				if ( target is Component component ) return (component.Scene, component.GetType());
				if ( target is GameObject go ) return (go.Scene, typeof( Component ));
			}
		}
		return (SceneEditorSession.Active?.Scene, typeof( Component ));
	}

	void UpdateEditorInputs()
	{
		var inputs = eventInputs.ToList();
		foreach ( var input in sceneInputs )
		{
			if ( input.Type is { } type && InputNameError( input ) is null )
				inputs.Add( new Script.Input( input.Name, type ) );
		}
		if ( script.UsesLegacyEvent ) inputs.Add( new Script.Input( "legacyEvent", typeof( Doo.LegacyEvent ) ) );
		editor.Inputs = inputs;
	}

	string InputNameError( Doo.SceneInput input )
	{
		if ( !Doo.SceneInput.IsValidName( input.Name ) ) return "Choose a valid script variable name.";
		if ( CountInputsNamed( input.Name ) > 1 ) return $"An input named '{input.Name}' already exists.";
		return null;
	}

	int CountInputsNamed( string name )
	{
		bool Matches( string other ) => string.Equals( name, other, StringComparison.OrdinalIgnoreCase );
		return eventInputs.Count( x => Matches( x.Name ) ) + sceneInputs.Count( x => Matches( x.Name ) );
	}

	void BuildSidebar()
	{
		sidebar.DeleteChildren( true );
		var inputs = sidebar.Add.Panel( "inputs-area" );
		SceneReferenceField.AcceptDrops( inputs, scene, typeof( object ), value => AddSceneInput( value is GameObject ? typeof( GameObject ) : value.GetType(), value ) );

		var header = inputs.Add.Panel( "inputs-header" );
		header.Add.Label( "Inputs", "heading" );
		header.AddChild( new PanelButton( "Add input", "add", "input-button", () => ChooseType() ) );
		var list = inputs.Add.Panel( "input-list" );
		var details = sidebar.Add.Panel( "input-details" );
		var count = eventInputs.Count + sceneInputs.Count;
		selected = Math.Clamp( selected, 0, Math.Max( 0, count - 1 ) );
		list.PreferScrollToBottom = selected == count - 1;
		if ( count == 0 )
		{
			list.Add.Label( "No inputs", "input-help" );
			details.Delete( true );
			return;
		}
		for ( int i = 0; i < count; i++ )
		{
			var index = i;
			var fromEvent = i < eventInputs.Count;
			var name = fromEvent ? eventInputs[i].Name : sceneInputs[i - eventInputs.Count].Name;
			var line = list.Add.Panel( "symbol-line" );
			var row = line.AddChild( new PanelButton( name, fromEvent ? "view_in_ar" : "link", "input-symbol", () =>
			{
				selected = index;
				BuildSidebar();
			} ) );
			if ( i != selected ) continue;
			line.AddClass( "selected" );
			if ( fromEvent )
			{
				var input = eventInputs[i];
				details.Add.Label( "Event input", "input-caption" );
				var declaration = details.Add.Panel( "input-declaration" );
				declaration.Add.Label( input.Type?.Name, "input-type" );
				declaration.Add.Label( name, "input-name" );
				if ( !string.IsNullOrEmpty( input.Description ) ) details.Add.Label( input.Description, "input-help" );
			}
			else
			{
				var sceneIndex = i - eventInputs.Count;
				var remove = line.AddChild( new PanelButton( null, "delete_outline", "iconbutton compact remove-input", () =>
				{
					sceneInputs.RemoveAt( sceneIndex );
					RefreshInputs();
				} ) );
				remove.Tooltip = "Remove input";
				BuildSceneInput( details, row, sceneIndex );
			}
		}
	}

	void BuildSceneInput( Panel details, PanelButton row, int index )
	{
		var input = sceneInputs[index];
		var type = input.Type;
		BuildInputSettings( details, row, index, type?.Name ?? input.TypeName );

		details.Add.Label( "Scene target", "input-caption target-caption" );
		details.AddChild( new SceneReferenceField( this, scene, type, input.Target.Value, value =>
		{
			sceneInputs[index] = sceneInputs[index] with { Target = new Variant( value ) };
			UpdateTitle();
		} ) );
	}

	void BuildInputSettings( Panel details, PanelButton row, int index, string typeName )
	{
		var nameRow = details.Add.Panel( "setting-row" );
		nameRow.Add.Label( "Name", "input-caption" );
		var name = nameRow.AddChild<Sandbox.UI.TextEntry>();
		name.Text = sceneInputs[index].Name;
		name.SetClass( "invalid", InputNameError( sceneInputs[index] ) is not null );
		name.OnTextEdited = text =>
		{
			sceneInputs[index] = sceneInputs[index] with { Name = text };
			row.Text = text;
			name.SetClass( "invalid", InputNameError( sceneInputs[index] ) is not null );
			UpdateEditorInputs();
			UpdateTitle();
		};
		var typeRow = details.Add.Panel( "setting-row" );
		typeRow.Add.Label( "Type", "input-caption" );
		var change = typeRow.AddChild( new PanelButton( typeName, () => ChooseType( index ) ) );
		change.Add.Icon( "expand_more" );
	}

	void RefreshInputs()
	{
		BuildSidebar();
		UpdateEditorInputs();
		UpdateTitle();
	}

	void ChooseType( int index = -1 )
	{
		picker?.Delete( true );
		picker = SceneObjectPicker.ChooseType( this, "Input type", type =>
		{
			if ( index < 0 )
			{
				AddSceneInput( type );
				return;
			}

			var input = sceneInputs[index];
			sceneInputs[index] = input with { TypeName = type.FullName, Target = type.IsInstanceOfType( input.Target.Value ) ? input.Target : default };
			RefreshInputs();
		} );
	}

	void AddSceneInput( Type type, object target = null )
	{
		var stem = InputNameFrom( (target as GameObject)?.Name ?? type.Name );
		var name = stem;
		var suffix = 2;
		while ( CountInputsNamed( name ) > 0 )
			name = stem + suffix++;

		selected = eventInputs.Count + sceneInputs.Count;
		sceneInputs.Add( new Doo.SceneInput { Name = name, TypeName = type.FullName, Target = new Variant( target ) } );
		RefreshInputs();
	}

	static string InputNameFrom( string label )
	{
		var words = new StringBuilder();
		var startOfWord = true;
		foreach ( var c in label )
		{
			if ( !char.IsLetterOrDigit( c ) )
			{
				startOfWord = true;
				continue;
			}

			words.Append( startOfWord ? char.ToUpperInvariant( c ) : c );
			startOfWord = false;
		}

		if ( words.Length == 0 ) return "target";
		if ( char.IsDigit( words[0] ) ) words.Insert( 0, '_' );
		var name = JsonNamingPolicy.CamelCase.ConvertName( words.ToString() );
		return Doo.SceneInput.IsValidName( name ) ? name : name + "Target";
	}
}
