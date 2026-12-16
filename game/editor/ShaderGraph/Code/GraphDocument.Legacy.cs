using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	private const string DraftVersionKey = "ShaderGraph2Version";

	// Development builds used a different version key and group tag. Normalize both
	// before taking any snapshots so the next save only emits current node names.
	private static bool UpgradeDraft( JsonObject asset )
	{
		if ( !asset.Remove( DraftVersionKey, out var version ) ) return false;
		asset.TryAdd( VersionKey, version );
		if ( asset["nodes"] is JsonArray nodes )
			foreach ( var node in nodes.OfType<JsonObject>() )
				if ( (string)node["_class"] == "ShaderGraph2Group" ) node["_class"] = GroupType;
		return true;
	}

	private static void UpgradeLegacyNodes( JsonObject asset, JsonArray nodes )
	{
		// The old preview started with a sky and a black clear color. New documents
		// use a flat background, so make the old defaults explicit on import.
		if ( asset["PreviewSettings"] == null ) asset["PreviewSettings"] = new JsonObject();
		if ( asset["PreviewSettings"] is JsonObject scene )
		{
			scene.TryAdd( "ShowSkybox", true );
			scene.TryAdd( "BackgroundColor", "0,0,0,1" );
		}

		// Before version 1, a named constant inside a function declared a public input.
		bool function = asset["IsSubgraph"]?.GetValue<bool>() == true;
		if ( function && asset["Version"]?.ToString() is null or "0" )
			UpgradeFunctionInputs( nodes );

		bool postProcess = ReadOption<AssetDomain>( asset["Domain"] ) == AssetDomain.PostProcess;
		HashSet<string> combines = null;
		List<JsonObject> textureCalls = null;
		foreach ( var node in nodes.OfType<JsonObject>() )
		{
			var kind = (string)node["_class"];
			switch ( kind )
			{
				case "SubgraphNode" when node["DefaultValues"] is JsonObject defaults:
					if ( defaults.Any( x => x.Key.StartsWith( "__tex_", StringComparison.Ordinal ) ) )
						(textureCalls ??= new()).Add( node );
					break;
				case "SubgraphInput":
					UpgradeEnum( node, "InputType", ["Float", "Float2", "Float3", "Color"] );
					break;
				case "FunctionResult" when node["FunctionOutputs"] is JsonArray outputs:
					foreach ( var port in outputs.OfType<JsonObject>() )
					{
						UpgradeEnum( port, "Preview", ["None", "Albedo", "Emission", "Opacity", "Normal", "Roughness", "Metalness", "AmbientOcclusion", "PositionOffset"] );
						// The original type picker offered booleans. Graph sockets carry masks as 0 or 1.
						if ( port["Type"]?.ToString() is "bool" or "Boolean" or "System.Boolean" or "System.Single" )
							port["Type"] = "float";
					}
					break;
				case "Blend":
					// Legacy Blend operands were Color properties. Array elements override white channel by channel.
					CompleteColorArray( node["DefaultA"] );
					CompleteColorArray( node["DefaultB"] );
					break;
				case "Float4":
					SetColorDefaults( node );
					break;
				case "Float":
				case "Float2":
				case "Float3":
					// Scalar bounds broadcast to every component, as in the original constructors.
					if ( !node.ContainsKey( "Min" ) ) node["Min"] = 0f;
					if ( !node.ContainsKey( "Max" ) ) node["Max"] = 1f;
					break;
				case "TextureSampler":
				case "TextureCube":
				case "TextureTriplanar":
				case "NormapMapTriplanar":
					// Materials address named textures directly and unnamed ones by stage and sample order.
					asset["LegacyTextureKeys"] = true;
					UpgradeTexture( node, kind, function );
					break;
				// A tangent-to-tangent transform only unpacks a normal. No mesh basis exists in a screen pass.
				case "TransformNormal" when postProcess &&
					ReadOption<DirectionSpace>( node["InputSpace"] ) == DirectionSpace.Tangent &&
					ReadOption<NormalOutputSpace>( node["OutputSpace"] ) == NormalOutputSpace.Tangent:
					node["_class"] = nameof( VectorMath.DecodeNormal );
					node.Remove( "InputSpace" );
					node.Remove( "OutputSpace" );
					break;
				case "CombineVector":
					if ( node["Identifier"]?.ToString() is {} id ) (combines ??= new()).Add( id );
					break;
			}
		}
		if ( textureCalls != null )
		{
			asset["LegacyTextureKeys"] = true;
			UpgradeTextureCalls( nodes, textureCalls );
		}

		static void CompleteColorArray( JsonNode value )
		{
			if ( value is JsonArray channels )
				while ( channels.Count < 4 ) channels.Add( 1f );
		}

		// Early Combine nodes called their four-component output "Vector".
		if ( combines == null ) return;
		foreach ( var node in nodes.OfType<JsonObject>() )
		{
			var kind = (string)node["_class"];
			foreach ( var (port, data) in node )
				if ( WireField( kind, port, data ) is {} edge && edge["Output"]?.ToString() == "Vector" &&
					edge["Identifier"]?.ToString() is {} id && combines.Contains( id ) )
					edge["Output"] = "XYZW";
		}
	}

	private static void UpgradeTexture( JsonObject node, string kind, bool function )
	{
		// An omitted image used the node constructor's asset. Explicit null
		// means the user cleared it and wants the fallback color instead.
		if ( kind == "TextureSampler" && node.TryGetPropertyValue( "Texture", out var stored ) )
		{
			node.Remove( "Texture" );
			node.TryAdd( "Image", stored );
		}
		if ( kind == "TextureCube" ) node.TryAdd( "Texture", "materials/skybox/skybox_workshop.vtex" );
		else node.TryAdd( "Image", "materials/dev/white_color.tga" );

		if ( node["Sampler"] is JsonObject sampler )
			UpgradeEnum( sampler, "Filter", ["Aniso", "Bilinear", "Trilinear", "Point"] );

		// Legacy texture nodes defaulted to DXT5. New graphs use the surface compiler's default format.
		if ( node["UI"] == null ) node["UI"] = new JsonObject();
		if ( node["UI"] is JsonObject texture )
		{
			if ( function && kind != "TextureCube" )
			{
				if ( node["Name"] is {} name ) texture.TryAdd( "Name", name.DeepClone() );
				texture["TextureSource"] = "Input";
			}
			UpgradeEnum( texture, "ImageFormat", ["DXT5", "DXT1", "RGBA8888", "BC7"] );
			UpgradeEnum( texture, "ColorSpace", ["Srgb", "Linear"] );
			UpgradeEnum( texture, "Extension", ["Color", "Normal", "Rough", "AO", "Metal", "Trans", "SelfIllum", "Mask"] );
			texture.TryAdd( "ImageFormat", "DXT5" );
			texture.TryAdd( "Extension", kind == "NormapMapTriplanar" ? "Normal" : "Color" );
			texture.TryAdd( "Processor", kind == "NormapMapTriplanar" ? "NormalizeNormals" : "None" );
		}
	}

	// Old calls kept image paths in DefaultValues by display name. Turn them into
	// ordinary texture wires so each call remains independently editable.
	private static void UpgradeTextureCalls( JsonArray nodes, List<JsonObject> calls )
	{
		var ids = nodes.OfType<JsonObject>().Select( n => Required( n, "Identifier" ) ).ToHashSet();
		foreach ( var group in calls.GroupBy( n => FunctionFields.Text( n["SubgraphPath"] ), StringComparer.OrdinalIgnoreCase ) )
		{
			if ( group.Key?.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) != true ) continue;
			var function = ReadTextureDeclarations( group.Key );
			if ( function?["nodes"] is not JsonArray body ) continue;
			var legacy = !function.ContainsKey( VersionKey ) && !function.ContainsKey( DraftVersionKey );
			int unnamed = 0;
			foreach ( var texture in body.OfType<JsonObject>() )
			{
				if ( (string)texture["_class"] is not ("TextureSampler" or "TextureTriplanar" or "NormapMapTriplanar") ) continue;
				if ( legacy ) UpgradeTexture( texture, (string)texture["_class"], true );
				if ( texture["UI"] is not JsonObject ui || ui["TextureSource"]?.ToString() != "Input" ) continue;
				var name = FunctionFields.Text( ui["Name"] );
				var key = "__tex_" + (string.IsNullOrEmpty( name ) ? $"Texture_{unnamed++}" : name);
				if ( FunctionFields.Text( texture["Identifier"] ) is not {} textureId ) continue;
				var socket = FunctionGraph.TextureSocket( textureId );
				foreach ( var call in group )
				{
					var defaults = (JsonObject)call["DefaultValues"];
					if ( !defaults.ContainsKey( key ) || call.ContainsKey( socket ) ) continue;
					var id = UniqueName( call["Identifier"] + "_" + socket, ids );
					var settings = (JsonObject)ui.DeepClone();
					settings.Remove( "TextureSource" );
					var image = new JsonObject
					{
						["_class"] = "TextureSampler", ["Identifier"] = id,
						["Image"] = defaults[key]?.DeepClone(), ["UI"] = settings
					};
					if ( call[ParentKey] is {} parent ) image[ParentKey] = parent.DeepClone();
					nodes.Add( image );
					call[socket] = new JsonObject { ["Identifier"] = id, ["Output"] = "Texture" };
					defaults.Remove( key );
				}
			}
		}
	}

	private static JsonObject ReadTextureDeclarations( string path )
	{
		// Read just the direct dependency once. Never recursively import a function
		// here. Leave unresolved overrides intact for the normal dependency diagnostics.
		try { return JsonNode.Parse( GraphAssets.ReadAsset( GraphAssets.Resolve( path ) ).Span ) as JsonObject; }
		catch ( Exception e ) when ( e is ArgumentException or IOException or UnauthorizedAccessException or JsonException ) { return null; }
	}

	// The old serializer accepted ordinal values as well as names. Resolve these
	// against the original order before any editor or renderer enum sees them.
	private static void UpgradeEnum( JsonObject fields, string key, ReadOnlySpan<string> names )
	{
		if ( fields[key] is JsonValue value && int.TryParse( value.ToString(), out var index ) && (uint)index < names.Length )
			fields[key] = names[index];
	}

	private static void UpgradeFunctionInputs( JsonArray nodes )
	{
		Dictionary<string, (JsonObject Node, NodeDefinition Type)> vectors = null;
		foreach ( var node in nodes.OfType<JsonObject>() )
		{
			if ( node["Name"] is not JsonValue field || !field.TryGetValue<string>( out var name ) || string.IsNullOrWhiteSpace( name ) ) continue;
			if ( (string)node["_class"] is not ("Float" or "Float2" or "Float3" or "Float4") ) continue;

			var definition = NodeCatalog.Find( (string)node["_class"] );
			var width = definition.ConstantWidth;
			var type = InputType( width );
			node["_class"] = "SubgraphInput";
			node["InputName"] = name;
			node["InputType"] = type;
			node.Remove( "Name" );
			if ( node["Value"] is {} value )
			{
				node.Remove( "Value" );
				// Legacy array decoders filled omitted vector components with zero and color channels with one.
				if ( width > 1 && value is JsonArray array )
					while ( array.Count < width ) array.Add( width == 4 ? 1f : 0f );
				node["Default" + type] = value;
			}
			if ( width > 1 ) (vectors ??= new())[Required( node, "Identifier" )] = (node, definition);
		}
		if ( vectors == null ) return;

		// A function input exposes the whole value. Share one Split Vector between its
		// old component wires and let normal canvas placement find room for it.
		HashSet<string> ids = null;
		var splits = new Dictionary<string, JsonObject>();
		foreach ( var node in nodes.OfType<JsonObject>() )
		{
			var kind = (string)node["_class"];
			foreach ( var (port, data) in node )
			{
				if ( WireField( kind, port, data ) is not {} wire || ReadSource( wire ) is not {} source ||
					!vectors.TryGetValue( source.Node, out var input ) ) continue;
				var index = Array.IndexOf( input.Type.Outputs, source.Output );
				if ( index <= 0 ) continue; // The first output is the whole vector.
				if ( !splits.TryGetValue( source.Node, out var split ) )
				{
					ids ??= nodes.OfType<JsonObject>().Select( n => Required( n, "Identifier" ) ).ToHashSet();
					split = new JsonObject
					{
						["_class"] = ChannelNodes.Split.Name,
						["Identifier"] = UniqueName( source.Node + "_split", ids ),
						["Input"] = new JsonObject { ["Identifier"] = source.Node, ["Output"] = input.Type.ComponentSource }
					};
					if ( input.Node[ParentKey] is {} parent ) split[ParentKey] = parent.DeepClone();
					splits.Add( source.Node, split );
				}
				wire["Identifier"] = (string)split["Identifier"];
				wire["Output"] = ChannelNodes.Split.Outputs[index - 1];
			}
		}
		foreach ( var split in splits.Values ) nodes.Add( split );
	}
}
