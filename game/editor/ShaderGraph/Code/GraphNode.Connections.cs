using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	private static readonly Dictionary<string, OutputSocket> empty = new();
	private Dictionary<string, OutputSocket> inputs;

	// The preview worker can still be reading the last snapshot. Copy only on its first subsequent edit.
	private bool sharedInputs;

	// The original endpoint distinguishes an undone edit from an explicit disconnect.
	private sealed class WireEdit( OutputSocket? original ) : IFieldEdit
	{
		public OutputSocket? Source { get; private set; }
		public bool Changed => Source != original;
		public bool Removed => Source == null;
		private JsonObject saved;

		public void Set( OutputSocket? source )
		{
			Source = source;
			saved = null;
		}

		// Keep extended wire metadata. Only materialize a wire at an asset boundary.
		public JsonNode Encode( JsonNode copy )
		{
			var wire = copy as JsonObject ?? new();
			wire["Identifier"] = Source.Value.Node;
			wire["Output"] = Source.Value.Output;
			return wire;
		}

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported )
		{
			saved ??= (JsonObject)Encode( imported?.DeepClone() );
			GraphDocument.WriteField( writer, key, saved );
		}
	}

	internal Dictionary<string, OutputSocket> Inputs => inputs ??= ReadInputs();
	private Dictionary<string, OutputSocket> CaptureInputs()
	{
		sharedInputs = true;
		return Inputs;
	}

	internal void SetSource( string port, OutputSocket? source )
	{
		var current = Inputs;
		if ( sharedInputs || current == empty )
		{
			inputs = new( current );
			sharedInputs = false;
		}
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( port, out var edit ) )
			fieldEdits.Add( port, edit = new WireEdit( Source( port ) ) );
		((WireEdit)edit).Set( source );
		if ( source is {} socket ) inputs[port] = socket;
		else inputs.Remove( port );
		previewChannels = null;
	}

	// Remap the detached copy before insertion. Keep the imported wire metadata intact
	// and reuse decoded positions and endpoints when duplicating a live selection.
	internal void RemapCopy( Dictionary<string, string> ids, GraphNode original = null )
	{
		if ( Kind == "CommentNode" && Comment.ExcludedNodes is {} excluded )
		{
			var copies = excluded.Where( ids.ContainsKey ).Select( id => ids[id] ).ToHashSet();
			Comment = Comment with { ExcludedNodes = copies.Count == 0 ? null : copies };
		}
		if ( original != null )
		{
			position = original.position;
			inputs = original.Inputs.Count == 0 ? empty : new( original.Inputs );
		}

		foreach ( var (port, source) in Inputs )
		{
			if ( source.Output == null ) continue;
			if ( ids.TryGetValue( source.Node, out var id ) )
			{
				inputs[port] = source with { Node = id };
				data[port]["Identifier"] = id;
			}
			else
			{
				inputs.Remove( port );
				data.Remove( port );
			}
		}
	}

	internal void InvalidateInputs()
	{
		inputs = null;
		previewChannels = null;
	}

	// Missing node definitions have no declared ports. Existing wire endpoints are still authoritative.
	internal string[] SavedInputs() => Export()
		.Where( pair => GraphDocument.WireField( Kind, pair.Key, pair.Value )?.ContainsKey( "Output" ) == true )
		.Select( pair => pair.Key ).ToArray();

	// Read endpoints directly from the immutable asset. Expanding a JsonObject per wire
	// would allocate a property dictionary and child nodes just to read two strings.
	private Dictionary<string, OutputSocket> ReadImportedWires()
	{
		Dictionary<string, OutputSocket> connected = null;
		foreach ( var field in FrozenFields.EnumerateObject() )
		{
			var wire = field.Value;
			if ( wire.ValueKind != JsonValueKind.Object || !wire.TryGetProperty( "Identifier"u8, out var id ) ) continue;
			var port = field.Name;
			if ( !GraphDocument.IsWirePort( Kind, port ) ) continue;

			// Keep the original decoder's diagnostics for missing outputs and non-string identifiers.
			var source = id.ValueKind == JsonValueKind.String &&
				wire.TryGetProperty( "Output"u8, out var output ) && output.ValueKind == JsonValueKind.String
				? new OutputSocket( id.GetString(), output.GetString() )
				: GraphDocument.ReadSource( data[port] );
			if ( source is { Node.Length: > 0 } socket ) (connected ??= new()).Add( port, socket );
		}
		return connected ?? empty;
	}

	private Dictionary<string, OutputSocket> ReadInputs()
	{
		if ( FrozenFields.ValueKind == JsonValueKind.Object && fieldEdits == null ) return ReadImportedWires();

		Dictionary<string, OutputSocket> connected = null;
		for ( int i = 0; i < data.Count; i++ )
		{
			var (port, value) = data.GetAt( i );
			if ( value is not JsonObject ) continue;
			if ( GraphDocument.WireField( Kind, port, value ) is {} wire && GraphDocument.ReadSource( wire ) is {} source )
				(connected ??= new()).Add( port, source );
		}
		if ( fieldEdits != null )
		{
			foreach ( var (port, edit) in fieldEdits )
			{
				if ( !edit.Changed ) continue;
				if ( edit is WireEdit { Source: {} socket } ) (connected ??= new())[port] = socket;
				else connected?.Remove( port );
			}
		}
		return connected ?? empty;
	}

	internal OutputSocket? Source( string port ) => Inputs.TryGetValue( port, out var source ) ? source : null;

	internal IEnumerable<GraphDiagnostic> Warnings( NodeDefinition function = null )
	{
		var wires = UnknownInputWires( function );
		if ( SupportsMaterialSettings && MaterialSettingsError is {} message )
			return wires.Append( new GraphDiagnostic( "Warning", message + " Repair material settings in Properties.", Id, "UI" ) );
		return wires;
	}

	public IEnumerable<GraphDiagnostic> UnknownInputWires( NodeDefinition function = null )
	{
		var connected = Inputs;
		if ( connected.Count == 0 ) return [];
		var kind = Kind;
		if ( kind == null ) return [];
		var definition = kind == "SubgraphNode" ? function : FunctionGraph.Describe( this, kind );
		if ( definition == null ) return [];
		ICollection<string> inputs = definition.Inputs;
		if ( kind == "FunctionResult" )
		{
			// Return wires use stable names. A missing declaration list must be repaired before diagnosing its wires.
			if ( Returns.Names is not {} names ) return [];
			inputs = names;
		}
		List<GraphDiagnostic> warnings = null;
		foreach ( var (port, source) in connected )
		{
			if ( source.Output == null || inputs.Contains( port ) ) continue;
			var name = kind == "SubgraphNode" ? Path.GetFileNameWithoutExtension( FunctionPath ) : definition.DisplayName;
			(warnings ??= new()).Add( new( "Warning", $"{name} has no input named '{port}'. Disconnect this unused wire or reconnect its source to a current input.", Id, port ) );
		}
		return warnings is null ? [] : warnings;
	}
}
