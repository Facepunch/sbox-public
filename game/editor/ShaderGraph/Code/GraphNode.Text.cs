using Sandbox;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// Dragging a shared default visits every caller. Decode the asset path once per target.
	private string functionPath;
	internal string FunctionPath => functionPath ??= ResolvePath( ReadFunction( data?["SubgraphPath"] ) );

	// The resource index folds case. Keep the authored spelling for the filename and caption.
	internal static string ResolvePath( ResourceId reference )
	{
		var resolved = reference.ResolvePath();
		return string.Equals( reference.Path, resolved, StringComparison.OrdinalIgnoreCase ) ? reference.Path : resolved;
	}

	// ResourceId accepts both legacy paths and the editor's Id/Path references.
	private static ResourceId ReadFunction( JsonNode field )
	{
		if ( field is not JsonObject ) return FunctionFields.Text( field );
		try { return field.Deserialize<ResourceId>( EditorJsonOptions ); }
		catch ( JsonException ) { return FunctionFields.Text( field["Path"] ); }
	}

	internal static JsonNode FunctionAsset( string path ) =>
		JsonSerializer.SerializeToNode( ResourceId.FromPath( path ), EditorJsonOptions );

	// Upgrade path-only calls and refresh the fallback path after an asset move.
	internal bool ResolveFunction()
	{
		var reference = ReadFunction( data["SubgraphPath"] );
		var resolved = ResolvePath( reference );
		if ( string.IsNullOrEmpty( resolved ) ) return false;

		var moved = resolved != reference.Path;
		functionPath = resolved;
		if ( !moved && reference.Guid.HasValue ) return false;
		if ( !reference.Guid.HasValue ) reference = ResourceId.FromPath( resolved );
		if ( !reference.Guid.HasValue ) return false;

		reference.Path = resolved;
		data["SubgraphPath"] = JsonSerializer.SerializeToNode( reference, EditorJsonOptions );
		InvalidateAsset();
		InvalidateCaption();
		return moved;
	}

	// Only a function input declares a label. On a function call, InputLabel and InputName
	// are legal socket names and can contain connections.
	private static string NonBlank( string text ) => string.IsNullOrWhiteSpace( text ) ? null : text;

	internal string GroupDescription => NonBlank( ReadText( nameof( GroupDescription ) ) );
	internal string Title => NonBlank( ReadText( "Title" ) );

	internal string BindingName( NodeDefinition type ) => type switch
	{
		{ HasImage: true } => NonBlank( TextureName ),
		{ IsParameter: true } => NonBlank( ParameterName ),
		_ => null
	};

	// Keep explicit labels ahead of live names. Never bake the fallback into the asset.
	internal string InstanceName( NodeDefinition type ) => Kind == "SubgraphNode" ? Title ?? type?.Title ?? CustomTitle
		: CustomTitle ?? BindingName( type )
		?? (type?.HasImage == true ? NonBlank( Texture.FileName ) : null);

	// The common case is an untitled node. Cache the absence of a title too.
	private (bool Read, string Text) caption;
	internal void InvalidateCaption() => caption = default;
	internal string CustomTitle
	{
		get
		{
			if ( caption.Read ) return caption.Text;
			var title = Title ?? Kind switch
			{
				"SubgraphInput" => NonBlank( Declaration.DisplayName ),
				"SubgraphNode" => NonBlank( System.IO.Path.GetFileNameWithoutExtension( FunctionPath ) ),
				_ => null
			};
			caption = (true, title);
			return title;
		}
	}

	internal string Bypass => bypass ??= Kind == "SubgraphNode" ? "" : ReadText( "BypassInput" ) ?? "";
	private string bypass;
	internal void SetBypass( GraphDocument document, string port ) => SetText( document, "BypassInput", port );

	internal void ResetMemberId( GraphDocument document ) => SetText( document, "SharedId", sharedId == null ? System.Guid.NewGuid().ToString( "N" ) : null );

	internal void SetGroupDescription( GraphDocument document, string value ) => SetText( document, nameof( GroupDescription ), value );
	internal void SetTitle( GraphDocument document, string title ) => SetText( document, "Title", title );
	internal void SetFunctionPath( GraphDocument document, string path ) => RepairField( document, "SubgraphPath", FunctionAsset( path ) );

	private string ReadText( string key ) => fieldEdits?.GetValueOrDefault( key ) is TextEdit edit
		? edit.Value : FunctionFields.Text( data?[key] );

	private void SetText( GraphDocument document, string key, string value )
	{
		var current = ReadText( key );
		if ( current == value ) return;
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( key, out var edit ) )
			fieldEdits.Add( key, edit = new TextEdit( key, current ) );
		if ( edit is not TextEdit text )
			throw GraphCompileException.At( Id, key, $"The field '{key}' is already used by another setting or connection." );
		document.History.SetSetting( document, this, text, value );
	}

	// Titles and reroute notes are visual only. Retargeting a function also changes the shader.
	private sealed class TextEdit( string key, string original ) : ISetting<string>, IFieldEdit
	{
		public string Value { get; set; } = original;
		private readonly string initial = original;
		public bool Changed => Value != initial;
		public bool Removed => Value == null;
		public JsonNode Encode( JsonNode copy ) => Value;
		public void Write( Utf8JsonWriter writer, string name, JsonNode imported ) => writer.WriteString( name, Value );

		public void Apply( GraphDocument document, GraphNode node, string value )
		{
			Value = value;
			node.InvalidateCaption();
			if ( key == "SharedId" )
			{
				node.sharedId = value;
				document.NotifyShaderNodeChanged( node );
			}
			else if ( key == "InputNames" )
			{
				node.multiSwitch = null;
				document.NotifyShaderNodeChanged( node );
			}
			else if ( key == "Slang" )
			{
				node.custom = null;
				node.importedInputs = null;
				document.NotifyShaderNodeChanged( node );
			}
			else if ( key == "BypassInput" )
			{
				node.bypass = value ?? "";
				document.NotifyShaderNodeChanged( node );
			}
			else node.InvalidateAsset();
		}
	}
}
