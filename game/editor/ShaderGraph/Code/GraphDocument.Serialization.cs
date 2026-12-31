using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	[SkipHotload] internal static readonly JsonSerializerOptions FileOptions = new( JsonSerializerOptions.Default )
	{
		WriteIndented = true,
		Converters = { new AssetWriter(), new NodeWriter( includeLayout: false ), new ColorWriter() }
	};

	// Clipboard nodes travel independently of the document, with their current layout.
	[SkipHotload] private static readonly JsonSerializerOptions ClipboardOptions = new()
	{
		Converters = { new NodeWriter( includeLayout: true ) }
	};

	// Two open graphs can have identical node IDs, for example after copying a graph file.
	private readonly Guid clipboardId = Guid.NewGuid();

	internal string SerializeSelection( IEnumerable<GraphNode> selection ) =>
		JsonSerializer.Serialize( new { ShaderGraph = clipboardId, Nodes = WithContents( selection ) }, ClipboardOptions );

	private static (JsonObject[] Nodes, Guid? Source) ReadSelection( string text )
	{
		if ( text.AsSpan().TrimStart() is not ['[' or '{', ..] ) return default;

		JsonNode clipboard;
		try { clipboard = JsonNode.Parse( text, documentOptions: new() { AllowDuplicateProperties = false } ); }
		catch ( JsonException ) { return default; }

		// Older selections are bare arrays with no known source document.
		Guid? source = null;
		if ( clipboard is JsonObject obj )
		{
			if ( obj["ShaderGraph"] is not JsonValue id || !id.TryGetValue<Guid>( out var graph ) ) return default;
			source = graph;
			clipboard = obj["Nodes"];
		}

		if ( clipboard is not JsonArray { Count: > 0 } nodes || nodes.Any( n => n is not JsonObject node ||
			node["_class"]?.GetValueKind() != JsonValueKind.String || node["Identifier"]?.GetValueKind() != JsonValueKind.String ) )
			return default;

		var assets = nodes.Cast<JsonObject>().ToArray();
		nodes.Clear();
		return (assets, source);
	}

	// Keep the engine's Gradient format, but round-trip HDR and very small color channels.
	private sealed class ColorWriter : JsonConverter<Color>
	{
		public override Color Read( ref Utf8JsonReader reader, Type type, JsonSerializerOptions options ) =>
			throw new NotSupportedException( "Write only." );

		public override void Write( Utf8JsonWriter writer, Color color, JsonSerializerOptions options ) =>
			GraphNumbers.WriteVector( writer, [color.r, color.g, color.b, color.a] );
	}

	public string Serialize() => JsonSerializer.Serialize( Asset(), FileOptions );
	internal byte[] SerializeUtf8() => Asset().SerializeUtf8();

	private static JsonElement Freeze( GraphNode node )
	{
		if ( node.FrozenFields.ValueKind == JsonValueKind.Undefined )
			node.FrozenFields = JsonSerializer.SerializeToElement( node, FileOptions );
		return node.FrozenFields;
	}

	// Imported settings never change. An asynchronous save owns the node order and every edited field.
	internal readonly record struct AssetSnapshot( JsonObject Settings, GraphOptions Options, GraphOptions Original,
		JsonObject Preview, List<GraphNode> Nodes, JsonElement[] Frozen, LayoutEdit[] Layout )
	{
		internal byte[] SerializeUtf8() => JsonSerializer.SerializeToUtf8Bytes( this, FileOptions );

		internal void WriteNodes( Utf8JsonWriter writer )
		{
			if ( Nodes != null )
			{
				foreach ( var node in Nodes ) node.WriteAsset( writer );
				return;
			}

			// Layout changes are already in file order.
			int edit = 0;
			for ( int i = 0; i < Frozen.Length; ++i )
			{
				if ( edit < Layout.Length && Layout[edit].Index == i ) Layout[edit++].WriteTo( writer, Frozen[i] );
				else Frozen[i].WriteTo( writer );
			}
		}
	}

	private AssetSnapshot Asset( JsonElement[] frozen = null, LayoutEdit[] layout = null ) => new( Settings, Options, importedOptions,
		preview is {} scene && scene != originalPreview ? scene.Write( Settings["PreviewSettings"], originalPreview ) : null,
		frozen == null ? nodes : null, frozen, layout );

	internal AssetSnapshot CaptureAsset()
	{
		var frozen = new JsonElement[nodes.Count];
		var layout = new LayoutEdit[nodes.Count( node => node.LayoutEdited )];
		int edit = 0;
		for ( int i = 0; i < nodes.Count; ++i )
		{
			var node = nodes[i];
			frozen[i] = Freeze( node );
			if ( node.LayoutEdited ) layout[edit++] = new( i, node );
		}
		return Asset( frozen, layout );
	}

	// A bulk move or regroup shares every member's content. Apply layout on the worker,
	// preserving original field order and spelling when undo restores imported values.
	internal readonly struct LayoutEdit( int index, GraphNode node )
	{
		public readonly int Index = index;
		private readonly bool moved = node.PositionEdited;
		private readonly Vector2 position = node.PositionEdited ? node.Position : default;
		private readonly bool regrouped = node.GroupEdited;
		private readonly string group = node.GroupId;

		internal void WriteTo( Utf8JsonWriter writer, JsonElement fields )
		{
			bool writePosition = moved, writeGroup = regrouped;
			writer.WriteStartObject();
			foreach ( var property in fields.EnumerateObject() )
			{
				if ( writePosition && property.NameEquals( "Position"u8 ) )
				{
					writer.WriteString( "Position"u8, GraphNode.FormatPosition( position ) );
					writePosition = false;
				}
				else if ( writeGroup && property.NameEquals( "GroupId"u8 ) )
				{
					if ( group != null ) writer.WriteString( "GroupId"u8, group );
					writeGroup = false;
				}
				else property.WriteTo( writer );
			}
			if ( writePosition ) writer.WriteString( "Position"u8, GraphNode.FormatPosition( position ) );
			if ( writeGroup && group != null ) writer.WriteString( "GroupId"u8, group );
			writer.WriteEndObject();
		}
	}

	private sealed class NodeWriter( bool includeLayout ) : JsonConverter<GraphNode>
	{
		public override GraphNode Read( ref Utf8JsonReader reader, Type type, JsonSerializerOptions options ) => throw new NotSupportedException();
		public override void Write( Utf8JsonWriter writer, GraphNode node, JsonSerializerOptions options ) => node.WriteAsset( writer, includeLayout );
	}

	// The file stores a domain enum. NodeDomain is a mask of supported node contexts.
	private enum AssetDomain { Surface, PostProcess, Sky }

	// Add Node only needs the function metadata, never the node models or their dependencies.
	internal static GraphOptions ReadOptions( ReadOnlyMemory<byte> asset ) =>
		ReadOptions( JsonNode.Parse( asset.Span ) as JsonObject ?? throw new JsonException() );

	private static GraphOptions ReadOptions( JsonObject asset ) => new(
		ReadOption<ShadingModel>( asset["ShadingModel"] ),
		ReadOption<BlendMode>( asset["BlendMode"] ),
		asset["Model"]?.ToString(),
		FunctionFields.Text( asset["MenuCategory"] ),
		FunctionFields.Text( asset["FunctionName"] ),
		ReadOption<RenderFace>( asset["RenderFace"] ),
		FunctionFields.Text( asset["FunctionDescription"] ) );

	// Legacy assets accept both numbers and case-insensitive names. Preserve invalid
	// options as null so an explicit repair to the default is still a document edit.
	private static T? ReadOption<T>( JsonNode value ) where T : struct, Enum
	{
		if ( value == null ) return default(T);
		var name = value.ToString();
		return !name.Contains( ',' ) && Enum.TryParse<T>( name, true, out var option ) && Enum.IsDefined( option )
			? option : null;
	}

	// Direct saves stream live nodes. Background saves only see immutable elements.
	private sealed class AssetWriter : JsonConverter<AssetSnapshot>
	{
		public override AssetSnapshot Read( ref Utf8JsonReader reader, Type type, JsonSerializerOptions options ) =>
			throw new NotSupportedException( "Use GraphDocument.Parse to upgrade imported assets." );

		public override void Write( Utf8JsonWriter writer, AssetSnapshot graph, JsonSerializerOptions options )
		{
			var (settings, current, original, preview, _, _, _) = graph;
			var shading = current.Shading != original.Shading ? Enum.GetName( current.Shading.Value ) : null;
			var blend = current.Blend != original.Blend ? Enum.GetName( current.Blend.Value ) : null;
			var faces = current.Faces != original.Faces ? Enum.GetName( current.Faces.Value ) : null;
			var modelChanged = current.Model != original.Model;
			var nameChanged = current.FunctionName != original.FunctionName;
			var descriptionChanged = current.FunctionDescription != original.FunctionDescription;
			var categoryChanged = current.MenuCategory != original.MenuCategory;
			writer.WriteStartObject();
			for ( int i = 0; i < settings.Count; i++ )
			{
				var (key, value) = settings.GetAt( i );
				if ( key == "nodes" )
				{
					writer.WriteStartArray( key );
					graph.WriteNodes( writer );
					writer.WriteEndArray();
				}
				else if ( key == "ShadingModel" && shading != null ) writer.WriteString( key, shading );
				else if ( key == "BlendMode" && blend != null ) writer.WriteString( key, blend );
				else if ( key == "RenderFace" && faces != null ) writer.WriteString( key, faces );
				else if ( key == "Model" && modelChanged )
				{
					if ( current.Model != null ) writer.WriteString( key, current.Model );
				}
				else if ( key == "FunctionName" && nameChanged ) continue;
				else if ( key == "FunctionDescription" && descriptionChanged ) continue;
				else if ( key == "MenuCategory" && categoryChanged ) continue;
				else if ( key == "PreviewSettings" ) WriteField( writer, key, preview ?? value );
				else WriteField( writer, key, value );
			}
			if ( nameChanged && current.FunctionName != null ) writer.WriteString( "FunctionName", current.FunctionName );
			if ( descriptionChanged && current.FunctionDescription != null ) writer.WriteString( "FunctionDescription", current.FunctionDescription );
			if ( categoryChanged && current.MenuCategory != null ) writer.WriteString( "MenuCategory", current.MenuCategory );
			if ( shading != null && !settings.ContainsKey( "ShadingModel" ) ) writer.WriteString( "ShadingModel", shading );
			if ( blend != null && !settings.ContainsKey( "BlendMode" ) ) writer.WriteString( "BlendMode", blend );
			if ( faces != null && !settings.ContainsKey( "RenderFace" ) ) writer.WriteString( "RenderFace", faces );
			if ( modelChanged && current.Model != null && !settings.ContainsKey( "Model" ) ) writer.WriteString( "Model", current.Model );
			if ( preview != null && !settings.ContainsKey( "PreviewSettings" ) ) WriteField( writer, "PreviewSettings", preview );
			writer.WriteEndObject();
		}
	}

	internal static void WriteField( Utf8JsonWriter writer, string name, JsonNode value )
	{
		writer.WritePropertyName( name );
		if ( value == null ) writer.WriteNullValue();
		else value.WriteTo( writer );
	}
}

internal sealed partial class GraphNode
{
	// Frozen fields keep the imported layout. Position and group edits travel separately.
	internal JsonElement FrozenFields { get; set; }
	internal bool LayoutEdited => PositionEdited || GroupEdited;
	internal void InvalidateAsset() => FrozenFields = default;

	// Imported fields stay intact. Project typed edits only when an asset is requested.
	internal interface IFieldEdit
	{
		bool Changed { get; }
		bool Removed { get; }
		// Export owns its copy and may update it in place. The streaming writer only reads the import.
		JsonNode Encode( JsonNode copy );
		void Write( Utf8JsonWriter writer, string key, JsonNode imported );
	}

	private Dictionary<string, IFieldEdit> fieldEdits;

	// A repair can replace an unreadable import. Restore the exact
	// token and its position on undo, including any unknown extension fields.
	internal void RepairField( GraphDocument document, string key, JsonNode replacement = null )
	{
		var original = data[key];
		if ( JsonNode.DeepEquals( original, replacement ) ) return;
		var index = data.IndexOf( key );
		document.History.Record( () => Apply( original ), () => Apply( replacement ), this );
		Apply( replacement );

		void Apply( JsonNode value )
		{
			if ( value == null ) data.Remove( key );
			else if ( data.ContainsKey( key ) ) data[key] = value;
			else data.Insert( index, key, value );

			if ( key == "SubgraphPath" )
			{
				functionPath = null;
				InvalidateCaption();
			}
			if ( key is "UI" or "Sampler" ) InvalidateMaterialSettings();
			if ( Kind == "FunctionResult" ) InvalidateInputs();
			document.NotifyShaderNodeChanged( this );
		}
	}

	// Format coordinates only when requested by a save or copy, once per distinct position.
	private string encodedPosition;
	private string EncodedPosition => encodedPosition ??= FormatPosition( Position );
	internal static string FormatPosition( Vector2 point ) => GraphNumbers.FormatComponents( [point.x, point.y], "G9" );

	// Clipboard, extraction and MCP need a complete node. Copies own all their fields.
	internal JsonObject Export( bool copy = false )
	{
		var asset = ExportFields( copy || LayoutEdited );
		if ( PositionEdited ) asset["Position"] = EncodedPosition;
		if ( GroupEdited )
		{
			if ( GroupId == null ) asset.Remove( "GroupId" );
			else asset["GroupId"] = GroupId;
		}
		return asset;
	}

	private JsonObject ExportFields( bool copy = false )
	{
		var asset = data;
		if ( copy || valueDirty || CommentChanged || fieldEdits != null || overrides is { Count: > 0 } )
			asset = (JsonObject)data.DeepClone();
		if ( valueDirty ) asset[EditedValueKey] = EncodeValue();
		if ( overrides is { Count: > 0 } ) ApplyOverrides( asset );
		if ( CommentChanged ) WriteComment( asset );
		if ( fieldEdits == null ) return asset;
		foreach ( var (key, edit) in fieldEdits )
		{
			if ( !edit.Changed ) continue;
			if ( edit.Removed ) asset.Remove( key );
			else asset[key] = edit.Encode( asset[key] );
		}
		return asset;
	}

	internal IEnumerable<string> FieldNames
	{
		get
		{
			foreach ( var (key, _) in data )
				if ( fieldEdits?.GetValueOrDefault( key ) is not { Changed: true, Removed: true } ) yield return key;
			if ( fieldEdits == null ) yield break;
			foreach ( var (key, edit) in fieldEdits )
				if ( edit.Changed && !edit.Removed && !data.ContainsKey( key ) ) yield return key;
		}
	}

	// Function arguments live under DefaultValues. Their names may also be wire
	// keys on the call itself, so keep the two namespaces separate.
	private void ApplyOverrides( JsonObject asset )
	{
		var fields = Kind == "SubgraphNode" ? asset["DefaultValues"] as JsonObject ?? new() : asset;
		foreach ( var (key, values) in overrides )
		{
			if ( values == null ) fields.Remove( key );
			else fields[key] = GraphNumbers.Encode( values, "R" );
		}
		if ( fields == asset ) return;
		if ( fields.Count == 0 ) asset.Remove( "DefaultValues" );
		else if ( fields.Parent == null ) asset["DefaultValues"] = fields;
	}

	// The editor loads gradients on the file worker. Leave a damaged import intact
	// so an unused ramp can still be opened and the affected node can be repaired.
	private RampValue ReadImportedRamp()
	{
		if ( data == null ) return null;
		try
		{
			var value = data["Gradient"]?.Deserialize<Gradient>() ?? DefaultRamp;
			if ( !IsValidRamp( value ) ) return null;
			value.FixOrder();
			return new( value );
		}
		catch ( JsonException ) { return null; }
	}

	private string EditedValueKey => !valueDirty ? null : ramp == null ? "Value" : "Gradient";

	private JsonNode EncodeValue() => ramp == null ? GraphNumbers.Encode( components, "R" )
		: JsonSerializer.SerializeToNode( ramp.Gradient, GraphDocument.FileOptions );

	private static void WriteValue( Utf8JsonWriter writer, string key, ReadOnlySpan<float> values, RampValue ramp = null )
	{
		if ( values.IsEmpty && ramp == null ) return; // Removed input override.
		writer.WritePropertyName( key );
		if ( ramp != null ) JsonSerializer.Serialize( writer, ramp.Gradient, GraphDocument.FileOptions );
		else if ( values.Length == 1 ) writer.WriteNumberValue( values[0] );
		else GraphNumbers.WriteVector( writer, values );
	}

	// A save streams layout, options and connections without cloning unrelated fields.
	internal void WriteAsset( Utf8JsonWriter writer, bool includeLayout = true )
	{
		bool editedInputs = overrides is { Count: > 0 };
		bool writePosition = includeLayout && PositionEdited;
		bool writeGroup = includeLayout && GroupEdited;
		bool unchanged = !valueDirty && !editedInputs && !writePosition && !writeGroup && fieldEdits == null;
		if ( unchanged || CommentChanged || (editedInputs && Kind == "SubgraphNode") )
		{
			(includeLayout ? Export() : ExportFields()).WriteTo( writer );
			return;
		}

		var fields = data;
		var valueKey = EditedValueKey;
		writer.WriteStartObject();
		for ( int i = 0; i < fields.Count; i++ )
		{
			var (key, value) = fields.GetAt( i );
			if ( key == "_class" ) writer.WriteString( key, Kind );
			else if ( key == "Identifier" ) writer.WriteString( key, Id );
			else if ( writePosition && key == "Position" )
			{
				writer.WriteString( "Position"u8, EncodedPosition );
				writePosition = false;
			}
			else if ( writeGroup && key == "GroupId" )
			{
				if ( GroupId != null ) writer.WriteString( "GroupId"u8, GroupId );
				writeGroup = false;
			}
			else if ( key == valueKey )
			{
				WriteValue( writer, key, components, ramp );
				valueKey = null;
			}
			else if ( editedInputs && overrides.TryGetValue( key, out var values ) )
				WriteValue( writer, key, values );
			else if ( fieldEdits == null || !fieldEdits.TryGetValue( key, out var edit ) || !edit.Changed )
				GraphDocument.WriteField( writer, key, value );
			else if ( !edit.Removed ) edit.Write( writer, key, value );
		}
		if ( valueKey != null ) WriteValue( writer, valueKey, components, ramp );
		if ( editedInputs )
			foreach ( var (key, values) in overrides )
				if ( !fields.ContainsKey( key ) ) WriteValue( writer, key, values );
		if ( fieldEdits != null )
		{
			foreach ( var (key, edit) in fieldEdits )
				if ( edit.Changed && !edit.Removed && !fields.ContainsKey( key ) ) edit.Write( writer, key, null );
		}
		if ( writePosition ) writer.WriteString( "Position"u8, EncodedPosition );
		if ( writeGroup && GroupId != null ) writer.WriteString( "GroupId"u8, GroupId );
		writer.WriteEndObject();
	}
}
