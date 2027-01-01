using Sandbox;
using Sandbox.Rendering;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public enum GraphTextureFormat
{
	[Title( "BC7" )] BC7,
	[Title( "DXT1" )] DXT1,
	[Title( "DXT5" )] DXT5,
	[Title( "RGBA8888" )] RGBA8888
}
// Keep the serialized values of supported legacy processors.
public enum GraphTextureProcessor { None = 0, Mod2XCenter = 1, NormalizeNormals = 2, Inverse = 7, Automatic = 100 }
public enum TextureSource { Local, Caller, Input }
public enum GraphTextureSpace { Automatic, [Title( "sRGB" )] Srgb, Linear }

internal sealed partial class SurfaceCompiler
{
	internal static readonly ShaderChoice[] SceneAddressModes = [AddressMode( "AddressU" ), AddressMode( "AddressV" )];
	internal static readonly ShaderChoice TextureFormat = new ShaderChoice<GraphTextureFormat>( "ImageFormat" )
		{ Description = "Choose the texture storage format. Compression trades detail for lower memory use.", SettingsKey = "UI", Preview = ChoicePreview.ImportOnly };
	internal static readonly ShaderChoice TextureProcessor = new ShaderChoice<GraphTextureProcessor>( "Processor", defaultValue: GraphTextureProcessor.Automatic )
		{ Description = "Select the processing applied when building the texture.", SettingsKey = "UI" };
	private static readonly ShaderChoice inputSpace = new ShaderChoice<GraphTextureSpace>( "ColorSpace" )
		{ Description = "Choose sRGB for color images or Linear for data such as masks.", SettingsKey = "UI", Preview = ChoicePreview.Declaration };
	private static readonly ShaderChoice<FilterMode> textureFilter = new( "Filter", value => value == "Aniso" ? "Anisotropic" : value, FilterMode.Anisotropic )
		{ Description = "Choose how samples are filtered between texels and at a distance.", SettingsKey = "Sampler", Preview = ChoicePreview.Declaration };
	internal static readonly ShaderChoice[] SamplerChoices = [
		textureFilter,
		AddressMode( "AddressU", "Sampler" ), AddressMode( "AddressV", "Sampler" )
	];
	internal static readonly ShaderChoice[] VolumeChoices = [.. SamplerChoices, AddressMode( "AddressW", "Sampler" )];
	internal static readonly ShaderChoice SourceChoice = new ShaderChoice<TextureSource>( "TextureSource" )
	{
		SettingsKey = "UI", Preview = ChoicePreview.Declaration,
		Description = "Input adds a texture socket to each call. Caller looks up a shared image by name. Both fall back to the local image."
	};
	internal static readonly ShaderChoice[] TextureChoices = [.. SamplerChoices, TextureFormat, inputSpace, TextureProcessor, SourceChoice];
	private static ShaderChoice AddressMode( string name, string settingsKey = null ) =>
		new ShaderChoice<TextureAddressMode>( name, value => value == "Mirror_Once" ? "MirrorOnce" : value )
		{ Description = "Choose how to handle texture coordinates outside the range from 0 to 1 on this axis.",
		  SettingsKey = settingsKey, Preview = settingsKey == null ? ChoicePreview.Uniform : ChoicePreview.Declaration };

	internal bool ReadsFrameBuffer { get; private set; }
	internal const string SceneSizeFunction = """
		float4 sg_sceneSize( Texture2D image, float2 uvScale )
		{
		    uint w, h;
		    image.GetDimensions( w, h );
		    float2 size = round( float2( w, h ) * uvScale );
		    return float4( size, 1.0 / size );
		}
		""";

	// The frame-buffer copy can extend beyond the view. Measure only the region sampled by screen UVs.
	internal static string SceneSize( bool post ) => post
		? "sg_sceneSize( g_tPostSceneColor, 1.0 )"
		: "sg_sceneSize( sg_frameBuffer, i.FrameBufferUvScale )";

	internal static int SceneSizeChannel( string output ) => output switch
	{
		"Width" => 0, "Height" => 1, "TexelWidth" => 2, "TexelHeight" => 3,
		_ => throw new ArgumentOutOfRangeException( nameof(output) )
	};

	internal Value SceneColor( GraphNode node, string output )
	{
		if ( !PostProcess && !surface.ReadsFrameBuffer )
		{
			surface.ReadsFrameBuffer = true;
			surface.fields.AppendLine( "    [Engine( EngineResource.FrameBufferCopy )] Texture2D sg_frameBuffer;" );
		}
		if ( output != "Result" )
		{
			Declare( "sg_sceneSize", SceneSizeFunction );
			return new( $"{SceneSize( PostProcess )}[{SceneSizeChannel( output )}]", 1 );
		}

		var uv = ConnectedInput( node, "Coords" )?.As( 2 ) ?? (PostProcess ? "i.Uv" : "i.ScreenUv");
		string Address( ShaderChoice choice, string axis )
		{
			var x = $"{uv}.{axis}";
			return SelectChoice( node, choice, index => (TextureAddressMode)index switch
			{
				TextureAddressMode.Clamp => $"saturate( {x} )",
				TextureAddressMode.Mirror => $"1 - abs( frac( {x} * 0.5 ) * 2 - 1 )",
				TextureAddressMode.MirrorOnce => $"(abs( {x} ) < 2 ? 1 - abs( abs( {x} ) - 1 ) : {x})",
				TextureAddressMode.Border => $"({x} < 0 || {x} > 1 ? 0.5 : {x})",
				_ => x
			} );
		}
		var coords = $"float2( {Address( SceneAddressModes[0], "x" )}, {Address( SceneAddressModes[1], "y" )} )";
		if ( PostProcess ) return new( $"g_tPostSceneColor.Sample( g_sAniso, {coords} ).rgb", 3 );
		return new( $"sg_frameBuffer.Sample( g_MaterialFiltering, {coords} * i.FrameBufferUvScale ).rgb", 3 );
	}

	private sealed record TextureSlot( string Field, string Name, bool Attribute, bool SrgbRead, bool SrgbInput, ImageInput Source, bool LegacyKeys );
	// The last material texture sampled for albedo represented the material in the old editor and light baker.
	private TextureSlot representativeTexture;
	private Dictionary<(GraphNode Node, string Name), TextureSlot> textures;
	private Dictionary<GraphNode, string> legacyPixelTextures, legacyVertexTextures;
	private HashSet<string> textureNames;
	internal readonly record struct ImageInput( string Path, Color Fallback, string Node, string Asset, string Kind )
	{
		// Raw image bytes use the input color space. A VTEX has already been cooked for sampling.
		internal bool DifferentReadSpaces { get; init; }
		internal bool IsCooked => Path.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) || Path.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase );

		internal GraphDiagnostic Missing => new( "Error",
			$"Could not find texture '{Path}'. Choose a mounted image or clear Image to use the default color.", Node, "Image", Asset )
			{ Summary = "Missing texture. Choose an image or clear Image to use the default color." };

		internal GraphDiagnostic Error( Texture texture )
		{
			if ( texture == null ) return Missing;
			return GraphAssets.TextureError( texture, Path, Kind ) is {} message
				? new( "Error", message, Node, "Image", Asset ) : null;
		}

		internal async Task<Texture> LoadAsync()
		{
			if ( string.IsNullOrWhiteSpace( Path ) ) return null;
			Texture texture;
			try { texture = await GraphAssets.LoadTextureAsync( Path ); }
			catch ( Exception e ) when ( e is not OperationCanceledException )
			{
				throw new GraphCompileException( new( "Error", $"Could not load texture '{Path}'. {e.Message}", Node, "Image", Asset ) );
			}
			if ( Error( texture ) is {} diagnostic ) throw new GraphCompileException( diagnostic );
			return texture;
		}

		internal static ImageInput From( GraphNode node, string asset = null )
		{
			var color = node.TextureDefault ?? throw GraphCompileException.At( node.Id, "DefaultColor", GraphNode.InvalidTextureColor );
			var path = node.ImagePath ?? throw GraphCompileException.At( node.Id, "Image", "Choose a mounted texture asset or clear the image." );
			if ( !GraphAssets.IsMountedImagePath( path ) )
				throw GraphCompileException.At( node.Id, "Image", "Choose a mounted texture asset." );
			return new( path, color, node.Id, asset, NodeCatalog.ImageKind( node.Kind ) );
		}
	}

	internal Dictionary<string, ImageInput> PreviewTextures => field ??= new();
	internal Action<ImageInput> CheckImage { get; init; }

	internal static readonly ShaderInput ArraySlice = new( "Slice", 1 )
	{
		IsIndex = true,
		Description = "Zero-based layer index in the texture array."
	};

	internal Value SampleVolume( GraphNode node, GraphNode texture = null )
	{
		surface.imageSamples++;
		var field = BindTexture( texture ?? node ).Field;
		var coords = ConnectedInput( node, "Coords" );
		var sampler = surface.TextureSampler( node );
		var uvw = (texture ?? node).Kind == "Texture2DArray"
			? $"float3( {sampler.Coordinates( coords?.As( 2 ) ?? "i.Uv" )}, {Operand( node, ArraySlice ).As( 1 )} )"
			: sampler.Coordinates( coords?.As( 3 ) ?? "float3( i.Uv, 0.5 )" );
		return new( vertexStage ? $"{field}.SampleLevel( {sampler}, {uvw}, 0 )" : $"{field}.Sample( {sampler}, {uvw} )", 4 );
	}

	internal const string PostViewDirection = "normalize( g_vCameraPositionWs - i.WorldPosition( i.Uv ) )";

	private string CubeDirection() => Sky ? "(-i.View)" : PostProcess ? PostViewDirection : ViewDirection().Code;

	internal Value SampleTexture( GraphNode node, bool cube, GraphNode texture = null )
	{
		surface.imageSamples++;
		texture ??= node;
		var (field, attribute, processor) = BindTexture( texture );
		var uv = ConnectedInput( node, "Coords" )?.As( cube ? 3 : 2 ) ??
			(cube ? CubeDirection() : "i.Uv");
		var sampler = surface.TextureSampler( node );
		if ( !cube ) uv = sampler.Coordinates( uv );
		var sample = vertexStage ? $"{field}.SampleLevel( {sampler}, {uv}, 0 )" :
			attribute || PostProcess ? $"{field}.Sample( {sampler}, {uv} )" : $"i.Sample( {field}, {uv}, {sampler} )";
		// Native texture attributes (including preview bindings) bypass i.Sample.
		// Match its explicit gradients and cube mip in the non-uniform light loop.
		if ( attribute && !vertexStage && !Sky && !PostProcess &&
			(lightingInput == MaterialInputs.Light || arguments != null && surface.HasLightHook) )
		{
			var direct = cube ? $"{field}.SampleLevel( {sampler}, {uv}, 0 )"
				: $"{field}.SampleGrad( {sampler}, {uv}, i.UvDdx, i.UvDdy )";
			sample = arguments == null ? direct : $"(i.Gradients ? {direct} : {sample})";
		}
		return new( ProcessPreviewSample( processor, sample ), 4 );
	}

	// Keep both binding modes on the same preview shader. Runtime textures bypass material processing.
	internal static readonly int NoProcessor = TextureProcessor.Index( nameof( GraphTextureProcessor.None ) );
	internal static readonly int InverseProcessor = TextureProcessor.Index( nameof( GraphTextureProcessor.Inverse ) );

	private string ProcessPreviewSample( string processor, string sample )
	{
		if ( processor == null ) return sample;

		// The cooker inverts all four linear channels. This affine operation commutes with texture filtering.
		var color = Local( new( sample, 4 ) ).Code;
		return $"({processor} == {InverseProcessor} ? 1.0 - {color} : {color})";
	}

	// Function texture inputs are resolved once against the material's blackboard. The sampler and
	// coordinates stay in the function. Image and processor edits use the declaring graph's bindings.
	private Dictionary<string, GraphNode> callerTextures;

	private GraphNode CallerTexture( GraphNode input )
	{
		if ( callerTextures == null )
		{
			callerTextures = new( StringComparer.OrdinalIgnoreCase );
			foreach ( var candidate in graph.Nodes )
				if ( candidate.Kind != null && NodeCatalog.Find( candidate.Kind )?.HasImage == true &&
					GraphDocument.TextureKey( candidate.TextureName ) is {} key )
					callerTextures.TryAdd( key, candidate );
		}
		if ( GraphDocument.TextureKey( input.TextureName ) is not {} name )
			throw GraphCompileException.At( input.Id, "Name", "Name this texture to receive it from a caller." );
		if ( !callerTextures.TryGetValue( name, out var owner ) ) return null;
		if ( NodeCatalog.ImageKind( owner.Kind ) != NodeCatalog.ImageKind( input.Kind ) )
			throw GraphCompileException.At( input.Id, "Name", $"Use the same texture dimension for '{name}' in the function and its caller." );
		ReferencedNodes?.Add( owner.Id );
		return owner;
	}

	private readonly record struct BoundTexture( string Field, bool Attribute, string Processor )
	{
		// Material slots are bindless. Render attributes and forwarded arguments are already native textures.
		public string Resource => Attribute ? Field : Field + ".Get()";
	}
	private bool PreviewProcessor => preview && !PostProcess;

	private string InspectTexture( GraphNode node, string kind, BoundTexture texture )
	{
		Program = null;
		var coords = kind switch
		{
			"TextureCube" => CubeDirection(),
			"Texture3D" => "float3( i.Uv, 0.5 )",
			"Texture2DArray" => "float3( i.Uv, 0 )",
			_ => "i.Uv"
		};
		var sample = $"{texture.Resource}.SampleLevel( {TextureSampler( node )}, {coords}, 0 )";
		return InspectChannels( new( ProcessPreviewSample( texture.Processor, sample ), 4 ) );
	}

	private BoundTexture TextureParameter( ShaderInput input )
	{
		arguments.TryAdd( input.Name, input );
		var field = $"arg{arguments.IndexOf( input.Name )}";
		return new( field, true, PreviewProcessor ? field + "_processor" : null );
	}

	private BoundTexture BindTexture( GraphNode node, bool fallback = false )
	{
		if ( arguments != null && node.Kind is not ("Texture3D" or "Texture2DArray") && !fallback )
		{
			var source = (TextureSource)SourceChoice.Read( node );
			if ( source == TextureSource.Input )
			{
				return TextureParameter( FunctionGraph.TextureArgument( node ) );
			}
			if ( source == TextureSource.Caller && graph != surface.graph && surface.CallerTexture( node ) is {} owner )
				return surface.BindTexture( owner );
		}

		// Early post effects sampled the frame through a texture attribute directly.
		// Reuse the post pass binding, preserving the sampler, UVs and alpha channel.
		if ( PostProcess && node.Kind == "TextureSampler" && node.TextureAttribute && node.TextureName == "ColorBuffer" )
		{
			surface.ReadsFrameBuffer = true;
			return new( "g_tPostSceneColor", true, null );
		}

		var slot = surface.TextureField( node, functionAsset, vertexStage, graph.UsesLegacyTextureKeys );
		if ( preview ) PreviewBindings[(node.Id, "Image")] = slot.Field;
		var processor = PreviewProcessor && node.Kind is not ("Texture3D" or "Texture2DArray")
			? BindPreview( node, TextureProcessor.Name, [node.TextureAttribute ? NoProcessor : TextureProcessor.Read( node )] )
			: null;
		return new( slot.Field, slot.Attribute || Sky, processor );
	}

	private TextureSlot TextureField( GraphNode node, string asset, bool vertex, bool legacyKeys )
	{
		textures ??= new();
		if ( node.HasInvalidUi )
			throw GraphCompileException.At( node.Id, "Name", "The texture settings are unreadable. Reset them in Properties or clear the texture name." );

		var name = GraphDocument.TextureKey( node.TextureName );
		// Repeated calls may bind different images with the same original parameter
		// name. Preview needs the same disambiguation, but never a stage key for an unnamed slot.
		if ( legacyKeys && (!preview || name != null) )
		{
			var stage = vertex ? (legacyVertexTextures ??= new()) : (legacyPixelTextures ??= new());
			if ( !stage.TryGetValue( node, out var key ) )
			{
				var stem = name ?? $"Texture_{(vertex ? "vs" : "ps")}_{stage.Count}";
				key = stem;
				for ( int suffix = 0; textureNames?.Contains( key ) == true && stage.ContainsValue( key ); ++suffix )
					key = $"{stem}_{suffix}";
				stage.Add( node, key );
			}
			name = key;
		}
		if ( textures.TryGetValue( (node, name), out var existing ) ) return existing;
		if ( name != null )
		{
			GraphDocument.CheckTextureKey( node, name );
			textureNames ??= new( StringComparer.OrdinalIgnoreCase );
			if ( !textureNames.Add( name ) )
			{
				foreach ( var (binding, texture) in textures )
					if ( binding.Item1.SharedId == node.SharedId && texture.Name == name ) return texture;
				throw GraphCompileException.At( node.Id, "Name", $"Another texture uses '{name}'. Give each texture a unique name." );
			}
		}

		var source = ImageInput.From( node, asset );
		CheckImage?.Invoke( source );

		var attribute = PostProcess || node.TextureAttribute;
		var normalMap = node.Kind == "NormapMapTriplanar";
		var srgbInput = (GraphTextureSpace)inputSpace.Read( node ) switch
		{
			GraphTextureSpace.Automatic => !normalMap,
			GraphTextureSpace.Srgb => true,
			_ => false
		};
		var srgb = node.SrgbRead ?? srgbInput;
		if ( preview && !attribute && srgb != srgbInput )
		{
			source = source with { DifferentReadSpaces = true };
			if ( !source.IsCooked ) srgb = srgbInput;
		}
		var field = preview || name == null ? $"sg_image{textures.Count}" : "Texture_" + name;
		var slot = new TextureSlot( field, name, preview || attribute, srgb, srgbInput, source, legacyKeys );
		textures.Add( (node, name), slot );
		if ( preview )
		{
			PreviewTextures.Add( field, source );
			Program?.Texture( field, srgb );
		}
		return slot;
	}

	// Assign automatic material keys after every reachable stage and function has reserved its explicit names.
	private void WriteTextureFields()
	{
		if ( textures == null ) return;
		int next = 0;
		foreach ( var ((node, _), slot) in textures )
		{
			// Preview attributes stay stable when a material key is renamed.
			var name = preview ? slot.Field : slot.Name;
			if ( name == null )
				do { name = $"Image{next++}"; } while ( textureNames?.Contains( name ) == true );

			// Borealis material records hold 2D and cube slots. Volumes and arrays use a native
			// global resource binding, populated through the draw's render attributes.
			if ( Sky )
			{
				WriteSkyTexture( node, slot, name );
				continue;
			}
			if ( slot.Source.Kind is "Texture3D" or "Texture2DArray" )
			{
				header.AppendLine( $"[Attribute( \"{Escape( name )}\" )] {slot.Source.Kind}<float4> {slot.Field};" );
				continue;
			}
			var srgb = slot.SrgbRead ? ", Srgb" : "";
			string options;
			if ( slot.Attribute )
			{
				// Preview textures have their own attribute names, separate from numeric Input0, Input1, ...
				options = $"Attribute( \"{name}\" ){srgb}";
			}
			else
			{
				var input = $"Inputs.{name}";
				// Borealis prefixes input names with "Texture" unless we supply the original .vmat key.
				var key = slot.LegacyKeys ? $"InputKey( {input}, \"{name}\" ), " : "";
				var suffix = node.TextureSuffix;
				GraphDocument.CheckTextureSuffix( node, suffix );
				var ending = suffix.Length == 0 ? "" : $"Suffix( {input}, \"_{suffix}\" ), ";
				var processor = TextureProcessor.Options[TextureProcessor.Read( node )];
				if ( processor == nameof( GraphTextureProcessor.Automatic ) && node.Kind == "NormapMapTriplanar" )
					processor = nameof( GraphTextureProcessor.NormalizeNormals );
				var process = processor == TextureProcessor.Default ? "" : $"Process( {input}, ImageOp.{processor} ), ";
				var format = TextureFormat.Options[TextureFormat.Read( node )];
				var pack = format == TextureFormat.Default ? "" : $"Pack( TextureFormat.{format} ), ";
				var inputSpace = slot.SrgbInput ? "Srgb" : "Linear";
				var outputSpace = slot.SrgbRead ? "Srgb" : "Linear";
				var image = slot.Source.Path;
				var color = slot.Source.Fallback;
				// A constant VTEX source uses byte channels. InputDefault alone supplies the material editor swatch.
				if ( image.Length == 0 )
				{
					Color32 pixel = color;
					image = $"[{pixel.r} {pixel.g} {pixel.b} {pixel.a}]";
				}
				var file = $", InputFile( {input}, \"{Escape( image )}\" )";
				options = $"ParameterKey( \"{name}\" ), Input( {input}, \"{Escape( node.MaterialGroup( "Textures" ) )}\" ), {key}InputSpace( {input}, ColorSpace.{inputSpace} ), {ending}{process}{pack}Channel( Mask.RGBA, {input}, ColorSpace.{outputSpace} ), InputDefault( {input}, {Number( color.r )}, {Number( color.g )}, {Number( color.b )}, {Number( color.a )} ){file}{srgb}";
				if ( ReferenceEquals( slot, representativeTexture ) && slot.Source.Kind != "TextureCube" )
					options += ", TextureAttribute( \"LightSim_DiffuseAlbedoTexture\" ), TextureAttribute( \"RepresentativeTexture\" )";
			}
			fields.AppendLine( $"    [{options}] {(slot.Source.Kind == "TextureCube" ? "TextureCube" : "Texture2D")} {slot.Field};" );
		}
	}

	// Use the same coordinate transforms for dynamic and fixed sampler settings.
	internal static string PreviewTextureAxes => string.Join( "\n    ",
		Enum.GetValues<TextureAddressMode>().Where( m => m != TextureAddressMode.Border )
			.Select( m => $"if ( mode == {(int)m} ) return {Sampler.Axis( m, "x" )};" ) );

	// A Slang sampler has one address mode. Keep the common case entirely in hardware.
	private readonly record struct Sampler( string Name, FilterMode Filter, TextureAddressMode U, TextureAddressMode V, TextureAddressMode? W, TextureAddressMode Address )
	{
		public override string ToString() => Name;

		// Match the saved shader's [Sampler] declaration, including the engine's default anisotropy.
		public SamplerState State => new()
		{
			Filter = Filter,
			AddressModeU = Address,
			AddressModeV = Address,
			AddressModeW = Address,
			MaxAnisotropy = 16
		};

		public bool HardwareAddressing => U == Address && V == Address && (W == null || W == Address);

		public string Coordinates( string uv )
		{
			if ( HardwareAddressing ) return uv;
			var x = Axis( U, $"({uv}).x" );
			var y = Axis( V, $"({uv}).y" );
			if ( W == null ) return $"float2( {x}, {y} )";
			var z = Axis( W.Value, $"({uv}).z" );
			return $"float3( {x}, {y}, {z} )";
		}

		public static string Axis( TextureAddressMode mode, string x ) => mode switch
		{
			TextureAddressMode.Wrap => $"frac( {x} )",
			TextureAddressMode.Clamp => $"saturate( {x} )",
			TextureAddressMode.Mirror => $"1 - abs( frac( {x} * 0.5 ) * 2 - 1 )",
			TextureAddressMode.MirrorOnce => $"saturate( abs( {x} ) )",
			_ => x // Border is handled by the sampler.
		};
	}

	private Sampler TextureSampler( GraphNode node )
	{
		if ( node.HasInvalidSampler )
			throw GraphCompileException.At( node.Id, "Sampler", "The sampler settings must be an object. Reset or replace the sampler." );
		var filter = textureFilter.ReadValue( node );
		var u = (TextureAddressMode)SamplerChoices[1].Read( node );
		var v = (TextureAddressMode)SamplerChoices[2].Read( node );
		TextureAddressMode? w = NodeCatalog.ImageKind( node.Kind ) == "Texture3D" ? (TextureAddressMode)VolumeChoices[3].Read( node ) : null;
		var address = TextureAddressMode.Clamp;
		if ( u == v && (w == null || u == w) && u != TextureAddressMode.MirrorOnce ) address = u;
		else if ( u == TextureAddressMode.Border || v == TextureAddressMode.Border || w == TextureAddressMode.Border ) address = TextureAddressMode.Border;
		var name = $"sg_sampler_{filter}_{address}";
		if ( Work.Declarations.Add( name ) )
		{
			samplerStates++;
			if ( Sky )
				header.AppendLine( $"SamplerState {name} < Filter( {filter} ); AddressU( {address} ); AddressV( {address} ); AddressW( {address} ); >;" );
			else
				header.AppendLine( $"[Sampler( Filter.{filter}, Address.{address} )] SamplerState {name};" );
		}
		return new( name, filter, u, v, w, address );
	}
}
