using Editor.Graphs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// Legacy offsets apply to every incoming wire. A drag overrides only the chosen socket.
	private sealed class Bend( float? original, bool imported = false ) : ISetting<float?>
	{
		public float? Value { get; set; } = original;
		private readonly float? initial = original;
		public bool Changed => Value != initial;
		public bool Keep => Changed ? Value.HasValue : imported;

		public void Apply( GraphDocument document, GraphNode node, float? value )
		{
			Value = value;
			node.InvalidateAsset();
		}
	}

	private sealed class WireLayout : IFieldEdit
	{
		public readonly Dictionary<(string Port, string Axis), Bend> Handles = new();

		// Split saved keys once. Function socket names may contain slashes.
		public WireLayout( JsonObject fields = null )
		{
			if ( fields == null ) return;
			foreach ( var (key, field) in fields )
			{
				var split = key.LastIndexOf( '/' );
				string port = split < 0 ? null : key[..split];
				float? offset = field is JsonValue number && number.TryGetValue<float>( out var value ) && float.IsFinite( value ) ? value : null;
				Handles[(port, key[(split + 1)..])] = new( offset, imported: true );
			}
		}

		public float? Offset( string port, string axis ) => Handles.TryGetValue( (port, axis), out var bend )
			? bend.Value : Handles.GetValueOrDefault( (null, axis) )?.Value;

		public bool Changed => Handles.Values.Any( static bend => bend.Changed );
		// Preserve untouched keys, including unrecognized data and legacy defaults.
		public bool Removed => !Handles.Values.Any( static bend => bend.Keep );

		public JsonNode Encode( JsonNode copy )
		{
			var fields = copy as JsonObject ?? new();
			foreach ( var ((port, axis), bend) in Handles )
			{
				if ( !bend.Changed ) continue;
				var key = $"{port}/{axis}";
				if ( bend.Value.HasValue || fields.ContainsKey( axis ) ) fields[key] = bend.Value;
				else fields.Remove( key );
			}
			return fields;
		}

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) =>
			GraphDocument.WriteField( writer, key, Encode( imported?.DeepClone() ) );
	}

	internal const string WireLayoutField = "HandleOffsets";
	private WireLayout Bends => fieldEdits?.GetValueOrDefault( WireLayoutField ) as WireLayout;

	// Preserve the asset keys used by existing graphs, including node-wide defaults.
	private static string Key( WireBend segment ) => segment switch
	{
		WireBend.Middle => "x",
		WireBend.Exit => "a",
		WireBend.Across => "y",
		WireBend.Entry => "b",
		_ => throw new ArgumentOutOfRangeException( nameof( segment ) )
	};

	internal bool HasWireBends => Bends is { Removed: false };
	internal float? HandleOffset( string port, WireBend segment ) => Bends?.Offset( port, Key( segment ) );

	internal void MoveHandle( GraphDocument document, string port, WireBend segment, float? value )
	{
		if ( string.IsNullOrEmpty( port ) || Source( port ) == null ) throw new ArgumentException( "Choose a connected input." );
		if ( value is float offset && !float.IsFinite( offset ) ) throw new ArgumentException( "Use a finite wire offset." );
		if ( value < 0 && segment is WireBend.Middle or WireBend.Exit ) throw new ArgumentException( "Use a non-negative offset from the output." );
		if ( value > 0 && segment == WireBend.Entry ) throw new ArgumentException( "Use a non-positive offset from the input." );
		var axis = Key( segment );
		var layout = Bends;
		var previous = layout?.Offset( port, axis );
		if ( previous == value ) return;
		if ( layout == null ) (fieldEdits ??= new()).Add( WireLayoutField, layout = new() );
		var handles = layout.Handles;
		if ( !handles.TryGetValue( (port, axis), out var bend ) )
			handles.Add( (port, axis), bend = new( previous ) );
		document.History.SetSetting( document, this, bend, value );
	}
}
