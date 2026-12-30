using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// A setting is edited in its native type. Preserve the original asset spelling on undo.
	internal interface ISetting<T>
	{
		T Value { get; set; }

		// Editing, undo and redo follow the same notification path.
		void Apply( GraphDocument document, GraphNode node, T value )
		{
			Value = value;
			document.NotifyShaderNodeChanged( node );
		}
	}

	// Options keep their imported representation until changed. An invalid import has index -1.
	internal sealed class OptionEdit : ISetting<int>, IFieldEdit
	{
		private readonly int original;
		private readonly int defaultIndex;

		public OptionEdit( string name, int index, ShaderChoice choice = null, int defaultIndex = -1 )
		{
			Name = name;
			Index = original = index;
			Choice = choice;
			this.defaultIndex = defaultIndex;
		}

		public ShaderChoice Choice { get; }
		public string Name { get; }
		public int Index { get; private set; }
		int ISetting<int>.Value { get => Index; set => Index = value; }
		public void Apply( GraphDocument document, GraphNode node, int value )
		{
			Index = value;
			node.previewOptions = null;
			document.NotifyShaderNodeChanged( node, Choice?.Preview == ChoicePreview.Declaration ? null : new( Option: this ) );
		}

		public bool Changed => Index != original;
		public bool Removed => Index == defaultIndex;
		public JsonNode Encode( JsonNode copy ) => Choice == null ? JsonValue.Create( Index != 0 ) : JsonValue.Create( Choice.SerializedOptions[Index] );

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported )
		{
			if ( Choice == null ) writer.WriteBoolean( key, Index != 0 );
			else writer.WriteString( key, Choice.SerializedOptions[Index] );
		}
	}

	// Only the asset nests choices under Sampler and UI. Preserve untouched fields,
	// including extension data and old enum spellings, when writing the block.
	private class OptionBlock : IFieldEdit
	{
		private List<OptionEdit> edits;
		public MaterialEdit Material { get; set; }

		public OptionEdit Find( string name )
		{
			if ( edits != null )
				foreach ( var edit in edits )
					if ( edit.Name == name ) return edit;
			return null;
		}

		public OptionEdit Add( ShaderChoice choice, int current )
		{
			var edit = new OptionEdit( choice.Name, current, choice, choice.DefaultIndex );
			(edits ??= new()).Add( edit );
			return edit;
		}

		public virtual bool Changed => Material?.Changed == true || edits?.Exists( static edit => edit.Changed ) == true;
		public bool Removed => false;

		public virtual JsonNode Encode( JsonNode copy )
		{
			var fields = copy as JsonObject ?? new();
			Material?.Encode( fields );
			if ( edits != null )
				foreach ( var edit in edits )
				{
					if ( !edit.Changed ) continue;
					if ( edit.Removed ) fields.Remove( edit.Name );
					else fields[edit.Name] = edit.Encode( null );
				}
			return fields;
		}

		protected virtual bool Replaced( string name ) => Find( name )?.Changed == true;
		protected virtual void WriteChanges( Utf8JsonWriter writer )
		{
			if ( edits == null ) return;
			foreach ( var edit in edits )
				if ( edit.Changed && !edit.Removed ) edit.Write( writer, edit.Name, null );
		}

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported )
		{
			writer.WriteStartObject( key );
			if ( imported is JsonObject fields )
				for ( int i = 0; i < fields.Count; i++ )
				{
					var (name, value) = fields.GetAt( i );
					if ( !Replaced( name ) && Material?.Replaced( name ) != true )
						GraphDocument.WriteField( writer, name, value );
				}
			Material?.Write( writer, imported as JsonObject );
			WriteChanges( writer );
			writer.WriteEndObject();
		}
	}

	private OptionBlock EditBlock( string key )
	{
		fieldEdits ??= new();
		if ( fieldEdits.TryGetValue( key, out var edit ) ) return (OptionBlock)edit;

		var definition = key == "UI" ? NodeCatalog.Find( Kind ) : null;
		OptionBlock block = definition switch
		{
			{ HasImage: true } => new TextureEdit( Texture ),
			{ ConstantWidth: > 0 } => new StyleEdit(),
			_ when key == "UI" && Kind == "SubgraphInput" => new StyleEdit(),
			_ => new OptionBlock()
		};
		fieldEdits.Add( key, block );
		return block;
	}

	// Share immutable indices with the worker. Missing fields use the node declaration's defaults.
	// The live document keeps its editable values and the original asset spelling for undo.
	private (string Name, int Index)[] previewOptions;

	private (string Name, int Index)[] ReadTextureOptions( ShaderChoice[] choices )
	{
		var values = new (string, int)[choices.Length];
		for ( int i = 0; i < choices.Length; i++ )
		{
			var choice = choices[i];
			values[i] = (choice.Name, ReadChoice( choice ) ?? choice.DefaultIndex);
		}
		return values;
	}

	// Copy only when a choice differs. Undo shares the original array with the worker again.
	private (string Name, int Index)[] CaptureTextureOptions( ShaderChoice[] choices, (string Name, int Index)[] original )
	{
		if ( fieldEdits == null ) return original;
		var values = original;
		for ( int i = 0; i < choices.Length; i++ )
		{
			if ( NestedOption( choices[i] ) is not { Changed: true } edit ) continue;
			if ( values == original ) values = [.. original];
			values[i].Index = edit.Index;
		}
		return values;
	}

	private (string Name, int Index)[] CaptureOptions( NodeDefinition definition )
	{
		var choices = definition.Choices;
		var toggle = definition.Toggle;
		(string Name, int Index)[] values = null;
		int count = 0;
		foreach ( var choice in choices )
			Add( choice.Name, ChoiceIndex( choice ) );
		if ( toggle != null ) Add( toggle.Name, ToggleIndex( toggle ) );
		return values ?? [];

		void Add( string name, int? index )
		{
			if ( !index.HasValue ) return;
			values ??= new (string, int)[choices.Length + (toggle == null ? 0 : 1)];
			values[count++] = (name, index.Value);
		}
	}

	private int? OptionIndex( string name )
	{
		if ( Option( name ) is {} edit ) return edit.Index;
		if ( (previewOptions ?? texture?.ImportedOptions) is {} options )
			foreach ( var option in options )
				if ( option.Name == name ) return option.Index;
		return null;
	}

	private OptionEdit Option( string name ) => fieldEdits?.GetValueOrDefault( name ) as OptionEdit;

	private OptionEdit EditOption( string name, int current, ShaderChoice choice = null, int defaultIndex = -1 )
	{
		if ( Option( name ) is {} existing ) return existing;
		var edit = new OptionEdit( name, current, choice, defaultIndex );
		(fieldEdits ??= new()).Add( name, edit );
		return edit;
	}

	private int? ToggleIndex( ShaderToggle toggle ) => OptionIndex( toggle.Name ) ?? data?[toggle.Name] switch
	{
		null => null,
		JsonValue stored when stored.TryGetValue<bool>( out var value ) => value ? 1 : 0,
		_ => -1
	};

	internal bool? Selected( ShaderToggle toggle ) => ToggleIndex( toggle ) switch
	{
		null => toggle.Default,
		-1 => null,
		var index => index != 0
	};

	internal void SetToggle( GraphDocument document, ShaderToggle toggle, bool value )
	{
		int fallback = toggle.Default ? 1 : 0;
		int current = ToggleIndex( toggle ) ?? fallback;
		int next = value ? 1 : 0;
		if ( current == next ) return;
		var edit = EditOption( toggle.Name, current, defaultIndex: fallback );
		document.History.SetSetting( document, this, edit, next, toggle.Name );
	}

	internal int SelectedIndex( ShaderChoice choice ) => ChoiceIndex( choice ) ?? choice.DefaultIndex;

	private OptionEdit NestedOption( ShaderChoice choice ) =>
		choice.SettingsKey is {} key && fieldEdits?.GetValueOrDefault( key ) is OptionBlock block ? block.Find( choice.Name ) : null;

	private int? ChoiceIndex( ShaderChoice choice ) => NestedOption( choice ) is { Changed: true } edit
		? edit.Index : OptionIndex( choice.Name ) ?? ReadChoice( choice );

	// Legacy texture settings can live inside a sampler or UI object. A damaged block needs repair.
	private int? ReadChoice( ShaderChoice choice )
	{
		if ( data is not {} settings ) return null;
		if ( choice.SettingsKey is {} key )
		{
			if ( data[key] is not {} block ) return null;
			if ( block is not JsonObject nested ) return -1;
			settings = nested;
		}
		if ( settings[choice.Name] is not {} field ) return null;
		// Compare imported names without creating strings. Index also handles enum aliases.
		if ( field is JsonValue value && value.TryGetValue<JsonElement>( out var element ) && element.ValueKind == JsonValueKind.String )
		{
			foreach ( var (name, index) in choice.EncodedOptions )
				if ( element.ValueEquals( name ) ) return index;
		}
		return choice.Index( field.ToString() );
	}

	internal void SetChoice( GraphDocument document, ShaderChoice choice, int index )
	{
		if ( (uint)index >= (uint)choice.Options.Length )
			throw new ArgumentException( $"Choose one of {string.Join( ", ", choice.Options )} for {choice.Name}." );
		var current = SelectedIndex( choice );
		if ( current == index ) return;
		OptionEdit edit;
		if ( choice.SettingsKey is {} key )
		{
			// A malformed block is a separate repair. Undo restores it after the choice.
			if ( current < 0 && data[key] is not (null or JsonObject) )
			{
				// Rebuild the material inspector and preview even for an import-only field.
				if ( key == "UI" && document.History.PendingEdit is {} pending && pending.ValueNode == Id ) pending.Port = key;
				RepairField( document, key );
				current = choice.DefaultIndex;
				if ( current == index ) return;
			}
			var block = EditBlock( key );
			edit = block.Find( choice.Name ) ?? block.Add( choice, current );
		}
		else edit = EditOption( choice.Name, current, choice );
		document.History.SetSetting( document, this, edit, index, choice.Name );
	}
}
