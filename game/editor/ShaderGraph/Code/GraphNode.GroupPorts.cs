using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// A group owns the order and names of its pins. Wires still address the child socket.
	internal readonly record struct GroupPort( string Node, string Port, bool Output, string Name = null )
	{
		// Nonzero values identify destinations of one input within this group only.
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )]
		public int Shared { get; init; }
		internal bool Matches( string node, string port ) => !Output && Node == node && Port == port;
	}
	internal const string GroupPortsField = "GroupPorts";

	internal string GroupPortLabel( NodeDefinition type, string port, bool output )
	{
		if ( Kind == "SplitVector" && output && port is "X" or "Y" or "Z" or "W" )
			return $"Component {"XYZW".IndexOf( port[0] ) + 1} ({port})";
		var title = InstanceName( type ) ?? type?.DisplayName ?? Kind;
		if ( Kind == "SplitVector" && !output && port == "Input" ) return "Vector";
		var label = type?.PortLabel( port, output ) ?? port;
		if ( Kind == "SubgraphNode" ) return label;
		if ( output && port is "Result" or "Out" || !output && port == "Input" ) return title;
		return label.Length > 1 ? label : $"{title} / {label}";
	}

	private sealed class Ports( GroupPort[] original ) : ISetting<GroupPort[]>, IFieldEdit
	{
		public GroupPort[] Value { get; set; } = original;
		private readonly GroupPort[] initial = original;
		public bool Changed => Value != initial;
		public bool Removed => Value.Length == 0;
		public JsonNode Encode( JsonNode copy ) => JsonSerializer.SerializeToNode( Value );
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported )
		{
			writer.WritePropertyName( key );
			JsonSerializer.Serialize( writer, Value );
		}

		public void Apply( GraphDocument document, GraphNode node, GroupPort[] value )
		{
			Value = value;
			node.InvalidateAsset();
		}
	}

	private Ports GroupPorts
	{
		get
		{
			if ( fieldEdits?.GetValueOrDefault( GroupPortsField ) is Ports ports ) return ports;
			GroupPort[] original = [];
			if ( data[GroupPortsField] is JsonArray saved )
			{
				try { original = saved.Deserialize<GroupPort[]>(); }
				catch ( JsonException ) { } // Old or damaged metadata still has its actual crossing wires.
			}
			(fieldEdits ??= new())[GroupPortsField] = ports = new( original );
			return ports;
		}
	}

	internal IReadOnlyList<GroupPort> DeclaredPorts => GroupPorts.Value;
	internal void SetGroupPorts( GraphDocument document, GroupPort[] ports )
	{
		if ( !GroupPorts.Value.AsSpan().SequenceEqual( ports ) )
			document.History.SetSetting( document, this, GroupPorts, ports );
	}

	internal static void RemapGroupPorts( JsonObject copy, Dictionary<string, string> ids )
	{
		if ( copy[GroupPortsField] is not JsonArray ports ) return;
		foreach ( var port in ports.OfType<JsonObject>() )
			if ( port["Node"] is {} id && ids.TryGetValue( id.ToString(), out var replacement ) )
				port["Node"] = replacement;
	}
}
