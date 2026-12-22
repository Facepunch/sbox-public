using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// The editor, preview worker and history use one value. Only the asset format
	// splits the name from the optional render-attribute flag.
	private readonly record struct Binding( string Name, bool? Attribute );
	private Binding? binding;
	private string parameterKey;

	private Binding Parameter => binding ??= new( data["Name"]?.ToString(),
		data["IsAttribute"] is JsonValue flag && flag.TryGetValue<bool>( out var enabled ) ? enabled : null );
	internal string ParameterName => Parameter.Name ?? "";
	internal bool? IsAttribute => Parameter.Attribute;
	internal bool UsesRenderAttribute => IsAttribute ?? Kind == "Branch";
	internal string ParameterKey( string prefix ) => parameterKey ??= GraphDocument.ParameterKey( ParameterName, prefix );

	internal void SetBinding( GraphDocument document, string name, bool? attribute )
	{
		var value = new Binding( name, attribute );
		if ( Parameter == value ) return;
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( "Name", out var edit ) )
		{
			var change = new BindingEdit( this, Parameter );
			edit = change;
			fieldEdits.Add( "Name", change );
			fieldEdits.Add( "IsAttribute", new AttributeField( change ) );
		}
		document.History.SetSetting( document, this, (BindingEdit)edit, value );
	}

	private sealed class BindingEdit( GraphNode node, Binding original ) : ISetting<Binding>, IFieldEdit
	{
		public Binding Original { get; } = original;
		public Binding Value
		{
			get => node.Parameter;
			set
			{
				node.binding = value;
				node.parameterKey = null;
				// A Branch changes its input list and options when it gains or loses a name.
				if ( node.Kind == "Branch" )
				{
					node.importedInputs = null;
					node.previewOptions = null;
				}
			}
		}
		public bool Changed => Value.Name != Original.Name;
		public bool Removed => Value.Name == null;
		public JsonNode Encode( JsonNode copy ) => Value.Name;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteString( key, Value.Name );
	}

	private sealed class AttributeField( BindingEdit edit ) : IFieldEdit
	{
		public bool Changed => edit.Value.Attribute != edit.Original.Attribute;
		public bool Removed => edit.Value.Attribute == null;
		public JsonNode Encode( JsonNode copy ) => edit.Value.Attribute.Value;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteBoolean( key, edit.Value.Attribute.Value );
	}
}
