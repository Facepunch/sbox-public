using System.Numerics;
using System.Text.Json;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Textures;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum TextureType
{
	Unknown,
	/// <summary>One dimension.</summary>
	Line,
	Flat,
	Volume,
	Cube,
	Array,
}

/// <summary>A step pictures go through, named by its algorithm.</summary>
public sealed record TextureProcessor( string Algorithm, string Option = "", Vector4 Values = default );

/// <summary>A picture a texture is made from.</summary>
public sealed class TextureInput
{
	/// <summary>What output channels call it.</summary>
	public string Name { get; set; } = "";

	/// <summary>
	/// The picture's path, a color in square brackets, "sequences" for the texture's own sprite sheet, or the name of texels
	/// the compile is given.
	/// </summary>
	public string File { get; set; } = "";

	public string ColorSpace { get; set; } = "";

	/// <summary>What the end of its name should say it is ("normal"), to turn height maps used as normal maps into them.</summary>
	public string Suffix { get; set; } = "";

	public string Type { get; set; } = "2D";

	public List<TextureProcessor> Processors { get; } = [];

	/// <summary>Store the picture's own file in the texture.</summary>
	public bool PassThrough { get; set; }

	/// <summary>How a flat picture is cut into the slices of a volume.</summary>
	public int SliceCount { get; set; } = -1;

	public int SliceWidth { get; set; } = -1;

	public int SliceHeight { get; set; } = -1;
}

/// <summary>Where some of a texture's channels come from.</summary>
public sealed class TextureOutputChannel
{
	public string From { get; set; } = "";

	public string To { get; set; } = "";

	public TextureProcessor Mips { get; set; } = new( "" );

	public string ColorSpace { get; set; } = "";

	public List<string> Inputs { get; } = [];
}

/// <summary>What a texture is made from and how: a <c>.vtex</c> file's contents.</summary>
public sealed class TextureSettings
{
	public List<TextureInput> Inputs { get; } = [];

	public List<TextureOutputChannel> Channels { get; } = [];

	/// <summary>"2D", "3D", "CUBE", "CUBEARRAY" or "2DARRAY".</summary>
	public string Type { get; set; } = "2D";

	public string Format { get; set; } = "";

	/// <summary>What channels nothing writes are.</summary>
	public Vector4 ClearColor { get; set; }

	/// <summary>No side of the texture or its mips is smaller.</summary>
	public int MinSize { get; set; }

	/// <summary>No side is larger, unless this is 0.</summary>
	public int MaxSize { get; set; }

	/// <summary>Sides are divided by this first.</summary>
	public int Reduce { get; set; }

	public Vector3 Clamp { get; set; }

	public bool NoLod { get; set; }

	/// <summary>Editors don't list it.</summary>
	public bool Hidden { get; set; }

	/// <summary>The part of the texture that shows, when it isn't all of it.</summary>
	public int DisplayWidth { get; set; }

	public int DisplayHeight { get; set; }

	public int MotionVectorDistance { get; set; }

	/// <summary>The sprite sheet's sequences, as JSON.</summary>
	internal JsonElement? Sequences { get; private set; }

	public static TextureType ParseType( string type ) => type?.ToUpperInvariant() switch
	{
		"1D" => TextureType.Line,
		"2D" => TextureType.Flat,
		"3D" => TextureType.Volume,
		"CUBE" or "CUBEARRAY" => TextureType.Cube,
		"2DARRAY" => TextureType.Array,
		_ => TextureType.Unknown,
	};

	/// <summary>Reads settings in either of the forms <c>.vtex</c> files have: DMX, or JSON with a sprite sheet.</summary>
	/// <exception cref="CompileException">They can't be read.</exception>
	public static TextureSettings Read( byte[] data )
	{
		try
		{
			return DmxFile.IsDmx( data ) ? Read( DmxFile.Read( data ).Root ) : ReadJson( data );
		}
		catch ( InvalidDataException e )
		{
			throw new CompileException( $"Can't read the texture's settings: {e.Message}" );
		}
		catch ( Exception e ) when ( e is JsonException or InvalidOperationException or FormatException )
		{
			throw new CompileException( $"Can't read the texture's settings: {e.Message}" );
		}
	}

	/// <summary>The settings as a <c>.vtex</c> file has them.</summary>
	public byte[] Write() => TextureSettingsWriter.Write( this );

	static TextureSettings Read( DmxElement root )
	{
		if ( !root.Type.Equals( "CDmeVtex", StringComparison.OrdinalIgnoreCase ) ) throw new InvalidDataException( $"it holds a {root.Type}, not a texture" );

		var settings = new TextureSettings
		{
			Type = root.Get( "m_outputTypeString", "" ),
			Format = root.Get( "m_outputFormat", "" ),
			ClearColor = root.Get<global::Vector4>( "m_outputClearColor" ),
			MinSize = root.Get<int>( "m_nOutputMinDimension" ),
			MaxSize = root.Get<int>( "m_nOutputMaxDimension" ),
			Reduce = root.Get<int>( "m_nOutputDimensionReduce" ),
			Clamp = root.Get<global::Vector3>( "m_vClamp" ),
			NoLod = root.Get<bool>( "m_bNoLod" ),
			Hidden = root.Get<bool>( "m_bHiddenAssetFlag" ),
			DisplayWidth = root.Get<int>( "m_nDisplayRectWidth" ),
			DisplayHeight = root.Get<int>( "m_nDisplayRectHeight" ),
			MotionVectorDistance = root.Get<int>( "m_nMotionVectorsMaxDistanceInPixels" ),
		};

		foreach ( var element in root.Elements( "m_inputTextureArray" ) )
		{
			var input = new TextureInput
			{
				Name = element.Get( "m_name", "" ),
				File = element.Get( "m_fileName", "" ),
				ColorSpace = element.Get( "m_colorSpace", "" ),
				Suffix = element.Get( "m_fileExt", "" ),
				Type = element.Get( "m_typeString", "" ),
				PassThrough = element.Get<bool>( "m_bPassThroughToCompiledVtex" ),
				SliceCount = element.Get( "m_n3DSliceCount", -1 ),
				SliceWidth = element.Get( "m_n3DSliceWidth", -1 ),
				SliceHeight = element.Get( "m_n3DSliceHeight", -1 ),
			};
			foreach ( var processor in element.Elements( "m_imageProcessorArray" ) ) input.Processors.Add( ReadProcessor( processor ) );
			settings.Inputs.Add( input );
		}

		foreach ( var element in root.Elements( "m_textureOutputChannelArray" ) )
		{
			var channel = new TextureOutputChannel
			{
				From = element.Get( "m_srcChannels", "" ),
				To = element.Get( "m_dstChannels", "" ),
				Mips = ReadProcessor( element.Element( "m_mipAlgorithm" ) ),
				ColorSpace = element.Get( "m_outputColorSpace", "" ),
			};
			channel.Inputs.AddRange( element.Array<string>( "m_inputTextureArray" ) );
			settings.Channels.Add( channel );
		}
		return settings;
	}

	static TextureProcessor ReadProcessor( DmxElement element ) =>
		element is null ? new( "" ) : new( element.Get( "m_algorithm", "" ), element.Get( "m_stringArg", "" ), element.Get<global::Vector4>( "m_vFloat4Arg" ) );

	static TextureSettings ReadJson( byte[] data )
	{
		using var document = JsonDocument.Parse( data.AsSpan().StartsWith( "\uFEFF"u8 ) ? data.AsMemory( 3 ) : data, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
		var root = document.RootElement.Clone();
		if ( root.ValueKind != JsonValueKind.Object ) throw new InvalidDataException( "it isn't an object" );

		string Text( string name, string fallback ) => root.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String ? value.GetString() : fallback;

		var settings = new TextureSettings { Type = Text( "OutputTypeString", "2D" ), Format = Text( "OutputFormat", "DXT5" ) };
		var input = new TextureInput { Name = "0", Type = settings.Type };
		var channel = new TextureOutputChannel { From = "rgba", To = "rgba", ColorSpace = Text( "OutputColorSpace", "linear" ) };
		channel.Inputs.Add( "0" );
		input.ColorSpace = Text( "InputColorSpace", "linear" );
		if ( root.TryGetProperty( "Sequences", out var sequences ) && sequences.ValueKind == JsonValueKind.Array )
		{
			settings.Sequences = sequences;
			input.File = SequencesFile;
			channel.Mips = new( Text( "OutputMipAlgorithm", "None" ) );
		}
		else if ( root.TryGetProperty( "Images", out var images ) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() == 1 )
		{
			input.File = images[0].ValueKind == JsonValueKind.String ? images[0].GetString() : images[0].TryGetProperty( "ImageFile", out var file ) ? file.GetString() : "";
		}
		else
		{
			throw new InvalidDataException( "it has no sequences or image" );
		}
		settings.Inputs.Add( input );
		settings.Channels.Add( channel );
		return settings;
	}

	/// <summary>An input with this name is the texture's own sprite sheet.</summary>
	internal const string SequencesFile = "sequences";
}
