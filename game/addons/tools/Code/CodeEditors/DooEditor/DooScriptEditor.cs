using Sandbox.UI;
using Sandbox.UI.Construct;

namespace Editor.CodeEditors;

/// <summary>
/// Edits the script on a single event property.
/// </summary>
internal sealed partial class DooScriptEditor : Panel
{
	readonly PanelWindow window;
	readonly ScriptControl editor;
	readonly Sandbox.UI.Label message;
	readonly SerializedProperty property;
	Doo original;
	Doo script;
	string saved;
	Panel prompt;

	bool IsDirty => editor.Source != saved || !sceneInputs.SequenceEqual( script.Inputs );

	internal DooScriptEditor( SerializedProperty property )
	{
		this.property = property;
		original = property.GetValue<Doo>();
		var converted = (original ?? new Doo()).TryConvertToScript( out script, out var error );
		window = new PanelWindow( property.DisplayName, new Vector2( 850, 480 ) ) { MinSize = new Vector2( 530, 300 ), KeepOnTop = true };
		Parent = window.Root;
		StyleSheet.Load( "/styles/scripteditor.scss" );
		AddClass( "editor-window script-editor doo-script-editor" );

		var toolbar = AddChild<Sandbox.UI.Toolbar>();
		toolbar.AddButton( "Save", "save", () => Save() ).Tooltip = "Save (Ctrl+S)";

		var split = AddChild<SplitContainer>();
		split.UpdateSplitFraction( 0.25f );
		split.MinimumFractionLeft = 0.16f;
		split.MinimumFractionRight = 0.4f;
		eventInputs = property.GetAttributes<Doo.ArgumentHintAttribute>().Select( x => new Script.Input( x.Name, x.Hint, x.Help ) ).ToList();
		sceneInputs = script.Inputs.OfType<Doo.SceneInput>().ToList();
		var owner = FindOwner( property );
		scene = owner.Scene;

		editor = split.Right.AddChild<ScriptControl>();
		editor.ReceiverType = owner.ReceiverType;
		sidebar = split.Left.Add.Panel( "event-inputs" );
		BuildSidebar();
		UpdateEditorInputs();
		editor.Source = script.Source ?? "";
		saved = editor.Source;
		editor.OnSourceChanged = _ => UpdateTitle();
		message = Add.Label( "", "editor-message" );
		message.Style.Display = DisplayMode.None;
		if ( !converted ) ShowMessage( $"This event still runs its original blocks. Conversion failed: {error}" );
		window.OnCloseRequested = RequestClose;
		FocusWindow();
	}

	void UpdateTitle() => window.Title = IsDirty ? $"{property.DisplayName} *" : property.DisplayName;

	internal void FocusWindow()
	{
		window.Focus();
		editor.FocusEditor();
	}

	bool CanSave()
	{
		if ( !property.IsValid() ) return false;
		for ( var obj = property.Parent; obj is not null; obj = obj.ParentProperty?.Parent )
		{
			if ( !obj.IsValid() || obj.Targets.Any( x => x is IValid { IsValid: false } ) ) return false;
			if ( obj.ParentProperty is not { } owner || owner.PropertyType.IsValueType ) continue;
			var target = obj is SerializedCollection collection ? collection.TargetObject : obj.Targets.FirstOrDefault();
			if ( !ReferenceEquals( owner.GetValue<object>(), target ) ) return false;
		}
		return ReferenceEquals( property.GetValue<Doo>(), original );
	}

	bool Save()
	{
		if ( !IsDirty ) return true;
		if ( !CanSave() )
		{
			ShowMessage( "The event changed outside this window. Copy your edits and reopen the event." );
			return false;
		}

		foreach ( var input in sceneInputs )
		{
			if ( InputNameError( input ) is not { } error ) continue;
			ShowMessage( error );
			return false;
		}

		if ( script.Source is null && !script.IsEmpty() && string.IsNullOrWhiteSpace( editor.Source ) )
		{
			ShowMessage( "Enter a replacement script before saving changes to this block event." );
			return false;
		}

		var value = string.IsNullOrWhiteSpace( editor.Source ) && sceneInputs.Count == 0 ? null : script.WithSource( editor.Source, sceneInputs );
		property.Parent.NoteStartEdit( property );
		try
		{
			property.SetValue( value );
		}
		finally
		{
			property.Parent.NoteFinishEdit( property );
		}
		if ( !ReferenceEquals( property.GetValue<Doo>(), value ) )
		{
			ShowMessage( "Could not save this event." );
			return false;
		}

		original = value;
		script = value ?? new Doo();
		saved = editor.Source;
		UpdateTitle();
		message.Style.Display = DisplayMode.None;
		return true;
	}

	void ShowMessage( string text )
	{
		message.Text = text;
		message.Style.Display = DisplayMode.Flex;
	}

	bool RequestClose()
	{
		if ( !IsDirty ) return true;
		if ( prompt.IsValid() ) return false;

		prompt = new ScriptSavePrompt( this, "Save changes to this event?", Save, window.Dispose, editor.FocusEditor );
		return false;
	}

	/// <summary>
	/// Saves the event when the author presses Ctrl+S.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Pressed && e.HasCtrl && e.Button == "s" && !prompt.IsValid() )
		{
			Save();
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}
}
