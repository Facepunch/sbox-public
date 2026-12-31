using System.Globalization;
using System.Text.Json;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// How every texture made from a picture should turn out, from the <c>.meta</c> file beside the picture.
/// </summary>
sealed record TextureOptions
{
	public static readonly TextureOptions None = new();

	public bool ClampU { get; init; }
	public bool ClampV { get; init; }
	public bool ClampW { get; init; }
	public int MaxSize { get; init; }
	public bool NoCompress { get; init; }
	public bool ForceBc7 { get; init; }
	public bool NoLod { get; init; }
	public bool NoMips { get; init; }
	public bool InvertNormals { get; init; }
	public float Brightness { get; init; } = 1;
	public float BrightnessOffset { get; init; }
	public string Format { get; init; } = "";

	/// <summary>Reads the options beside a picture. There are none if there's no file.</summary>
	public static TextureOptions Read( CompileContext context, string picture )
	{
		var data = context.ReadInput( picture + ".meta", optional: true );
		if ( data is null || data.Length == 0 ) return None;

		JsonElement root;
		try
		{
			using var document = JsonDocument.Parse( data.AsSpan().StartsWith( "\uFEFF"u8 ) ? data.AsMemory( 3 ) : data, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
			root = document.RootElement.Clone();
		}
		catch ( JsonException e )
		{
			throw new CompileException( $"Can't read {picture}.meta: {e.Message}" );
		}
		if ( root.ValueKind != JsonValueKind.Object ) return None;

		return new()
		{
			ClampU = Flag( root, "clampu" ),
			ClampV = Flag( root, "clampv" ),
			ClampW = Flag( root, "clampw" ),
			MaxSize = (int)Number( root, "maxres" ),
			NoCompress = Flag( root, "nocompress" ),
			ForceBc7 = Flag( root, "forcebc7" ),
			NoLod = Flag( root, "nolod" ),
			NoMips = Flag( root, "nomip" ),
			InvertNormals = Flag( root, "legacy_source1_inverted_normal" ),
			Brightness = Number( root, "brightness", 1 ),
			BrightnessOffset = Number( root, "brightness_offset" ),
			Format = root.TryGetProperty( "output_format", out var format ) && format.ValueKind == JsonValueKind.String ? format.GetString() : "",
		};
	}

	/// <summary>Options for a texture made from pictures with these and <paramref name="other"/>.</summary>
	public TextureOptions With( TextureOptions other ) => new()
	{
		ClampU = ClampU || other.ClampU,
		ClampV = ClampV || other.ClampV,
		ClampW = ClampW || other.ClampW,
		MaxSize = Math.Max( MaxSize, other.MaxSize ),
		NoCompress = NoCompress || other.NoCompress,
		ForceBc7 = ForceBc7 || other.ForceBc7,
		NoLod = NoLod || other.NoLod,
		NoMips = NoMips || other.NoMips,
		InvertNormals = InvertNormals || other.InvertNormals,
		Brightness = Brightness != 1 ? Brightness : other.Brightness,
		BrightnessOffset = BrightnessOffset != 0 ? BrightnessOffset : other.BrightnessOffset,
		Format = Format.Length > 0 ? Format : other.Format,
	};

	static bool Flag( JsonElement root, string name ) => Number( root, name ) != 0;

	static float Number( JsonElement root, string name, float fallback = 0 )
	{
		if ( !root.TryGetProperty( name, out var value ) ) return fallback;
		return value.ValueKind switch
		{
			JsonValueKind.True => 1,
			JsonValueKind.False => 0,
			JsonValueKind.Number => value.GetSingle(),
			JsonValueKind.String when float.TryParse( value.GetString(), CultureInfo.InvariantCulture, out var number ) => number,
			_ => fallback,
		};
	}
}
