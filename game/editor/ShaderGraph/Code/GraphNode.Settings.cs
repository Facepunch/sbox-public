using Sandbox;
using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	internal bool SupportsMaterialSettings => Kind is "Branch" or "Boolean" ||
		Kind != null && NodeCatalog.Find( Kind ) is { ConstantWidth: > 0 } or { HasImage: true };

	private JsonObject MaterialSettings => data["UI"] as JsonObject;
	private static string ReadName( JsonObject settings ) => settings?["Name"] is JsonValue value &&
		value.TryGetValue<string>( out var name ) ? name : null;
	private static bool? ReadFlag( JsonNode field ) => field is JsonValue value &&
		value.TryGetValue<bool>( out var enabled ) ? enabled : null;
	private static int Priority( JsonObject group ) => group?["Priority"] is JsonValue value &&
		value.TryGetValue<int>( out var order ) ? order : 0;

	private static string InvalidTextureBinding( JsonObject ui )
	{
		if ( ui?["Name"] is {} name && name.GetValueKind() != JsonValueKind.String ) return "Name";
		if ( ui?["IsAttribute"] is {} flag && ReadFlag( flag ) == null ) return "IsAttribute";
		return null;
	}

	// Return the owner so a repair removes only the unreadable field, preserving its siblings.
	private static readonly string[] GroupKeys = ["PrimaryGroup", "SecondaryGroup"];
	private (JsonObject Owner, string Key) InvalidMaterialField( JsonObject ui )
	{
		static bool InvalidPriority( JsonNode value ) => value != null && (value is not JsonValue scalar || !scalar.TryGetValue<int>( out _ ));
		if ( Kind != null && NodeCatalog.Find( Kind )?.HasImage == true )
		{
			if ( InvalidTextureBinding( ui ) is {} field ) return (ui, field);
			if ( ui["SrgbRead"] is {} srgb && ReadFlag( srgb ) == null ) return (ui, "SrgbRead");
		}
		if ( InvalidPriority( ui["Priority"] ) && Details?.PriorityChanged != true ) return (ui, "Priority");
		foreach ( var key in GroupKeys )
		{
			if ( ui[key] == null ) continue;
			var renamed = key == "PrimaryGroup" && Details?.GroupChanged == true;
			if ( ui[key] is not JsonObject group )
			{
				if ( renamed ) continue;
				return (ui, key);
			}
			if ( !renamed && group["Name"] is {} name && name.GetValueKind() != JsonValueKind.String ) return (group, "Name");
			if ( InvalidPriority( group["Priority"] ) && !(key == "PrimaryGroup" && Details?.GroupOrderChanged == true) ) return (group, "Priority");
		}
		return default;
	}

	internal string MaterialSettingsError
	{
		get
		{
			if ( defaults != null ) return defaults.Warning;
			if ( texture?.Metadata is {} metadata ) return metadata.Warning;
			if ( HasInvalidUi ) return "The saved material settings are unreadable.";
			if ( data["UI"] is not JsonObject ui || InvalidMaterialField( ui ) is not ({} owner, var key) ) return null;
			return key switch
			{
				"Priority" => "Invalid material priority. Using zero.",
				"Name" when owner == ui => "Ignoring an invalid texture name.",
				"Name" => "Ignoring an invalid material group name.",
				"IsAttribute" => "Invalid texture binding. Using a material input.",
				"SrgbRead" => "Invalid sRGB read setting. Using the texture input color space.",
				_ => "Ignoring an unreadable material group."
			};
		}
	}

	internal void RepairMaterialSettings( GraphDocument document )
	{
		if ( MaterialSettingsError == null ) return;
		var ui = MaterialSettings?.DeepClone().AsObject();
		while ( ui != null && InvalidMaterialField( ui ) is ({} owner, var key) ) owner.Remove( key );
		RepairField( document, "UI", ui );
	}

	// Both Group and texture Input accept the material editor's group/subgroup/item path.
	internal string MaterialGroup( string fallback )
	{
		if ( defaults != null ) return defaults.Group;
		if ( texture?.Metadata is {} metadata ) return metadata.Group;
		var ui = MaterialSettings;
		var secondary = ui?["SecondaryGroup"] as JsonObject;
		var group = ParameterGroup;
		if ( string.IsNullOrEmpty( group ) ) group = fallback;
		var subgroup = ReadName( secondary );
		var groupOrder = GroupOrder;
		var subgroupOrder = Priority( secondary );
		var order = ParameterOrder;
		if ( !string.IsNullOrEmpty( subgroup ) || groupOrder != 0 || subgroupOrder != 0 || order != 0 )
			group = string.Create( System.Globalization.CultureInfo.InvariantCulture, $"{group},{groupOrder}/{subgroup},{subgroupOrder}/{order}" );
		return group;
	}

	internal bool HasInvalidUi => texture?.Metadata?.InvalidUi ?? data["UI"] is not (null or JsonObject);

	// The compiler needs the resolved material settings, never the editable UI
	// and sampler objects (which can contain arbitrary legacy extension data).
	private sealed record TextureMetadata( string Group, string Suffix, bool? SrgbRead, bool InvalidUi,
		bool InvalidSampler, string Warning );

	private GraphNode CaptureTexture( ShaderChoice[] choices )
	{
		var input = Texture;
		input.Metadata ??= new( MaterialGroup( "Textures" ), TextureSuffix, SrgbRead,
			HasInvalidUi, HasInvalidSampler, MaterialSettingsError );
		input.ImportedOptions ??= ReadTextureOptions( choices );
		previewOptions ??= CaptureTextureOptions( choices, input.ImportedOptions );
		return new( Id, Kind )
		{
			inputs = CaptureInputs(),
			texture = new( input.Path, input.Properties ) { Metadata = input.Metadata },
			previewOptions = previewOptions,
			SnapshotRevision = SnapshotRevision
		};
	}

	internal void InvalidateMaterialSettings()
	{
		InvalidateMaterialDetails();
		if ( texture != null ) texture.ImportedOptions = null;
		previewOptions = null;
	}

	private void InvalidateMaterialDetails()
	{
		defaults = null;
		if ( texture != null ) texture.Metadata = null;
	}

	// Keep image and fallback together. A worker needs only these values, never the live edit objects.
	private readonly record struct TextureProperties( Color? Fallback, string Name, bool Attribute );
	private sealed class TextureInput( string path, TextureProperties properties )
	{
		private string fileName;
		public string FileName => fileName ??= System.IO.Path.GetFileNameWithoutExtension( Path );
		public string Path
		{
			get;
			set { field = value; fileName = null; }
		} = path;
		public TextureProperties Properties = properties;
		public TextureMetadata Metadata;
		public (string Name, int Index)[] ImportedOptions;
	}

	private TextureInput texture;
	private TextureInput Texture => texture ??= new( ImportedImagePath,
		new( ReadTextureDefault(), ReadName( MaterialSettings ), ReadFlag( MaterialSettings?["IsAttribute"] ) ?? false ) );
	internal string ImagePath => Texture.Path;
	internal Color? TextureDefault => Texture.Properties.Fallback;
	internal string TextureName => Texture.Properties.Name;
	internal bool TextureAttribute => Kind is "Texture3D" or "Texture2DArray" || Texture.Properties.Attribute;

	// Legacy cube nodes store their image under Texture. Null signals a malformed path, "" uses the fallback.
	private string ImageKey => Kind == "TextureCube" ? "Texture" : "Image";
	private string ImportedImagePath => data[ImageKey] switch
	{
		null => "",
		JsonValue path when path.TryGetValue<string>( out var text ) => text,
		_ => null
	};

	private sealed class ImageEdit( TextureInput input ) : ISetting<string>, IFieldEdit
	{
		private readonly string original = input.Path;
		public string Value { get => input.Path; set => input.Path = value; }
		public bool Changed => Value != original;
		public bool Removed => false;
		public JsonNode Encode( JsonNode copy ) => Value;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteString( key, Value );
	}

	internal void SetImage( GraphDocument document, string path )
	{
		if ( ImagePath == path ) return;
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( ImageKey, out var edit ) )
			fieldEdits.Add( ImageKey, edit = new ImageEdit( Texture ) );
		document.History.SetSetting( document, this, (ImageEdit)edit, path, "Image" );
	}

	internal bool HasInvalidSampler => texture?.Metadata?.InvalidSampler ?? data?["Sampler"] is not (null or JsonObject);
	internal bool? SrgbRead => texture?.Metadata is {} metadata ? metadata.SrgbRead : ReadFlag( MaterialSettings?["SrgbRead"] );

	// The asset stores the binding and fallback together with unrelated material metadata.
	// Keep the typed edit independent of that metadata so grouping and sampler edits compose.
	private sealed class TextureEdit( TextureInput input ) : OptionBlock, ISetting<TextureProperties>
	{
		private string EditedColor => Value.Fallback is {} color && color != Original.Fallback ? GraphNumbers.FormatColor( color ) : null;
		public TextureProperties Original { get; } = input.Properties;
		public TextureProperties Value { get => input.Properties; set => input.Properties = value; }
		public override bool Changed => Value != Original || base.Changed;

		public void Apply( GraphDocument document, GraphNode node, TextureProperties value )
		{
			// Binding changes and repairs to invalid imports still need validation in callers.
			bool colorOnly = Value.Fallback.HasValue && value.Fallback.HasValue &&
				Value.Name == value.Name && Value.Attribute == value.Attribute;
			Value = value;
			document.NotifyShaderNodeChanged( node, colorOnly ? new GraphHistory.PreviewEdit() : null );
		}

		public override JsonNode Encode( JsonNode copy )
		{
			var ui = base.Encode( copy ).AsObject();
			if ( EditedColor is {} color ) ui["Default"] = color;
			if ( Value.Name != Original.Name )
			{
				if ( Value.Name == null ) ui.Remove( "Name" );
				else ui["Name"] = Value.Name;
			}
			if ( Value.Attribute != Original.Attribute ) ui["IsAttribute"] = Value.Attribute;
			return ui;
		}

		protected override bool Replaced( string name ) => name switch
		{
			"Default" => Value.Fallback != Original.Fallback,
			"Name" => Value.Name != Original.Name,
			"IsAttribute" => Value.Attribute != Original.Attribute,
			_ => base.Replaced( name )
		};

		protected override void WriteChanges( Utf8JsonWriter writer )
		{
			base.WriteChanges( writer );
			if ( EditedColor is {} color ) writer.WriteString( "Default", color );
			if ( Value.Name != Original.Name && Value.Name != null ) writer.WriteString( "Name", Value.Name );
			if ( Value.Attribute != Original.Attribute ) writer.WriteBoolean( "IsAttribute", Value.Attribute );
		}
	}

	private TextureEdit EditTexture() => (TextureEdit)EditBlock( "UI" );

	internal void SetTextureBinding( GraphDocument document, string name, bool attribute, string previewPort = null )
	{
		if ( attribute && string.IsNullOrWhiteSpace( name ) )
			throw GraphCompileException.At( Id, "Name", "Name the texture before exposing it as a render attribute." );

		// Remove damaged imported fields on replacement so their warnings follow undo.
		var history = document.History;
		if ( HasInvalidUi ) RepairField( document, "UI" );
		else if ( InvalidTextureBinding( MaterialSettings ) != null )
		{
			if ( history.PendingEdit is {} edit ) edit.IsParameterRename = false;
			var ui = MaterialSettings.DeepClone().AsObject();
			while ( InvalidTextureBinding( ui ) is {} field ) ui.Remove( field );
			RepairField( document, "UI", ui.Count == 0 ? null : ui );
		}

		var value = Texture.Properties with { Name = name, Attribute = attribute };
		if ( Texture.Properties != value ) history.SetSetting( document, this, EditTexture(), value, previewPort );
	}

	internal const string InvalidTextureColor = "Choose a valid default texture color.";

	internal Color TextureResetColor => Kind == "NormapMapTriplanar" ? new Color( 0.5f, 0.5f, 1f ) : Color.White;

	private Color? ReadTextureDefault()
	{
		if ( MaterialSettings?["Default"] is {} stored ) return GraphNumbers.ReadColor( stored );
		return TextureResetColor;
	}

	internal void SetTextureDefault( GraphDocument document, Color color )
	{
		if ( TextureDefault == color ) return;
		var edit = EditTexture();
		document.History.SetSetting( document, this, edit, edit.Value with { Fallback = color }, "DefaultColor" );
	}

	// A custom suffix takes precedence over the texture type's default.
	internal string TextureSuffix
	{
		get
		{
			if ( texture?.Metadata is {} metadata ) return metadata.Suffix;
			var custom = CustomSuffix;
			return custom.Length > 0 ? custom : GraphDocument.NormalizeSuffix( MaterialSettings?["Extension"]?.ToString() );
		}
	}
}
