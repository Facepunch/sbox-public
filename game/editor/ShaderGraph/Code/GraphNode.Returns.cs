using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// Offer only repairs that preserve every readable output declaration and its wire.
	internal string OutputListRepair => Returns.HasUnnamed ? "Repair output names" :
		!Returns.HasInvalidEntries ? null : data["FunctionOutputs"] switch
		{
			JsonArray => "Remove invalid output entries",
			null or JsonObject { Count: 0 } => "Create empty output list",
			_ => null
		};

	internal string ImportedOutputName( FunctionOutput port ) =>
		(data["FunctionOutputs"][port.Index]["Name"] as JsonValue)?.ToString();

	internal FunctionReturns AddReturn( FunctionOutput port )
	{
		if ( !Returns.HasInvalidEntries || data["FunctionOutputs"] is JsonArray ) return Returns.Add( port );
		if ( data["FunctionOutputs"] == null ) return new( Id, [port], null );
		throw GraphCompileException.At( Id, "FunctionOutputs", "Restore the function output list on the Function Result node." );
	}

	internal void RemoveBrokenWire( GraphDocument document, string key )
	{
		if ( data[key] is JsonObject wire && (wire.ContainsKey( "Identifier" ) || wire.ContainsKey( "Output" )) )
			RepairField( document, key );
	}

	// Preserve readable ports on damaged imports. The compiler reports invalid entries when used.
	private FunctionReturns ReadReturns()
	{
		if ( data["FunctionOutputs"] is not JsonArray ports )
			return new( Id, [], invalidEntry: 0 );

		var outputs = new FunctionOutput[ports.Count];
		int? invalidEntry = null;
		int count = 0;
		for ( int i = 0; i < ports.Count; i++ )
		{
			if ( ports[i] is not JsonObject port )
			{
				invalidEntry ??= i + 1;
				continue;
			}
			outputs[count++] = new( FunctionFields.OutputKey( port ), port["Type"]?.ToString(),
				FunctionFields.Text( port["Label"] ), FunctionFields.Text( port["Preview"] ), FunctionFields.Order( port["Priority"] ), i );
		}
		if ( count != outputs.Length ) Array.Resize( ref outputs, count );
		return new( Id, outputs, invalidEntry );
	}

	// Call signatures and shader generation share one immutable declaration per function input.
	private NodeDefinition functionSockets;
	internal NodeDefinition FunctionSockets => functionSockets ??= FunctionGraph.ReadSockets( this );

	private FunctionReturns returns;
	internal FunctionReturns Returns => returns ??= ReadReturns();
	private sealed record ChannelMap( NodeDefinition Material, IReadOnlyDictionary<string, FunctionOutput> Channels );
	private ChannelMap previewChannels;

	internal void InvalidateInterface()
	{
		functionSockets = null;
		argument = null;
		previewChannels = null;
	}

	internal void SetReturns( FunctionReturns ports )
	{
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( "FunctionOutputs", out var edit ) )
			fieldEdits.Add( "FunctionOutputs", edit = new ReturnField( Returns ) );

		((ReturnField)edit).Current = returns = ports;
		previewChannels = null;
	}

	// Imported declarations keep their original indices even after other ports are
	// deleted. Patch only changed fields at export, preserving IDs and extension data.
	private sealed class ReturnField( FunctionReturns original ) : IFieldEdit
	{
		public FunctionReturns Current;
		public bool Changed => !ReferenceEquals( Current, original );
		public bool Removed => false;

		public JsonNode Encode( JsonNode copy )
		{
			var entries = Entries( copy ).ToArray();
			(copy as JsonArray)?.Clear(); // Detach retained entries from the private copy.
			return new JsonArray( entries );
		}

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported )
		{
			writer.WriteStartArray( key );
			foreach ( var entry in Entries( imported ) )
			{
				if ( entry == null ) writer.WriteNullValue();
				else entry.WriteTo( writer );
			}
			writer.WriteEndArray();
		}

		// Stream untouched entries straight from the import, including malformed
		// entries until the user explicitly repairs the list.
		private IEnumerable<JsonNode> Entries( JsonNode source )
		{
			var ports = Current.Declared;
			int old = 0, next = 0;
			if ( source is JsonArray list )
			{
				foreach ( var item in list )
				{
					if ( item is not JsonObject )
					{
						if ( Current.HasInvalidEntries ) yield return item;
						continue;
					}
					var before = original.Declared[old++];
					if ( next == ports.Length || ports[next].Index != before.Index ) continue;
					var port = ports[next++];
					if ( port == before ) { yield return item; continue; }

					var entry = item.DeepClone().AsObject();
					if ( port.Name != before.Name ) entry["Name"] = port.Name;
					if ( port.Priority != before.Priority ) entry["Priority"] = port.Priority;
					if ( port.Type != before.Type ) entry["Type"] = port.Type;
					if ( port.Label != before.Label ) Set( entry, "Label", port.Label );
					if ( port.Channel != before.Channel ) Set( entry, "Preview", port.Channel );
					yield return entry;
				}
			}

			for ( ; next < ports.Length; ++next )
			{
				var port = ports[next];
				var entry = new JsonObject { ["Id"] = port.NewId, ["Name"] = port.Name, ["Type"] = port.Type, ["Priority"] = port.Priority };
				if ( port.Label != null ) entry["Label"] = port.Label;
				if ( port.Channel != null ) entry["Preview"] = port.Channel;
				yield return entry;
			}

			static void Set( JsonObject entry, string field, string value )
			{
				if ( value == null ) entry.Remove( field );
				else entry[field] = value;
			}
		}
	}

	// The last connected return for a channel wins in priority order. Without a mapping, preview the first connected return.
	internal IReadOnlyDictionary<string, FunctionOutput> PreviewChannels( NodeDefinition material )
	{
		if ( ReferenceEquals( previewChannels?.Material, material ) ) return previewChannels.Channels;

		var channels = new Dictionary<string, FunctionOutput>();
		FunctionOutput? first = null;
		var outputs = Returns;
		for ( int i = 0; i < outputs.Count; i++ )
		{
			ref readonly var port = ref outputs[i];
			if ( port.Name is not {} name || FunctionGraph.TextureKind( port.Type ) != null || Source( name ) == null ) continue;
			first ??= port;
			if ( port.Channel is {} channel && material.Inputs.Contains( channel ) ) channels[channel] = port;
		}
		if ( channels.Count == 0 && first != null ) channels["Albedo"] = first.Value;
		previewChannels = new( material, channels );
		return channels;
	}
}

// Asset spellings shared by the importer and edits to legacy declarations.
internal static class FunctionFields
{
	internal static string Text( JsonNode field ) => field is JsonValue v && v.TryGetValue<string>( out var text ) ? text : null;
	internal static int Order( JsonNode field ) => field is JsonValue v && v.TryGetValue<int>( out var order ) ? order : 0;
	internal static int InputOrder( JsonObject input ) => Order( input["PortOrder"] );
	internal static string InputLabel( JsonObject input ) => (string)input["InputLabel"] ?? GraphDocument.Required( input, "InputName" );
	internal static string OutputKey( JsonObject port ) => Text( port["Name"] ) is {} name && !string.IsNullOrWhiteSpace( name ) ? name : null;
}
