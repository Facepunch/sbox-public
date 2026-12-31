namespace Sandbox.AssetCompiler.Textures;

/// <summary>How a compiled texture stores its texels.</summary>
public enum TextureFormat
{
	Unknown,

	Dxt1,
	Dxt1Alpha,
	Dxt3,
	Dxt5,
	Dxt5Normal,
	Ati1,
	Ati2,
	Bc6h,
	Bc7,

	I8,
	Ia88,
	Rgba8888,
	Bgra8888,
	R16,
	Rg1616,
	Rgba16161616,
	R16F,
	Rg1616F,
	Rgba16161616F,
	R32F,
	Rg3232F,
	Rgb323232F,
	Rgba32323232F,
}

static class TextureFormats
{
	/// <param name="Id">The number a texture's header has for it, or 0 for ones that only stand for another.</param>
	/// <param name="Bytes">Of a texel, or of a block of 4x4.</param>
	/// <param name="Deep">Keeps more than 8 bits of each channel as they are, so its colors are always linear.</param>
	readonly record struct Info( string Name, byte Id, int Bytes, bool Blocks = false, bool Deep = false );

	static readonly Dictionary<TextureFormat, Info> formats = new()
	{
		[TextureFormat.Dxt1] = new( "DXT1", 1, 8, true ),
		[TextureFormat.Dxt1Alpha] = new( "DXT1_ONEBITALPHA", 0, 8, true ),
		[TextureFormat.Dxt3] = new( "DXT3", 0, 16, true ),
		[TextureFormat.Dxt5] = new( "DXT5", 2, 16, true ),
		[TextureFormat.Dxt5Normal] = new( "DXT5_NM", 0, 16, true ),
		[TextureFormat.Ati1] = new( "ATI1N", 27, 8, true ),
		[TextureFormat.Ati2] = new( "ATI2N", 21, 16, true ),
		[TextureFormat.Bc6h] = new( "BC6H", 19, 16, true ),
		[TextureFormat.Bc7] = new( "BC7", 20, 16, true ),
		[TextureFormat.I8] = new( "I8", 3, 1 ),
		[TextureFormat.Ia88] = new( "IA88", 22, 2 ),
		[TextureFormat.Rgba8888] = new( "RGBA8888", 4, 4 ),
		[TextureFormat.Bgra8888] = new( "BGRA8888", 28, 4 ),
		[TextureFormat.R16] = new( "R16", 5, 2, Deep: true ),
		[TextureFormat.Rg1616] = new( "RG1616", 6, 4, Deep: true ),
		[TextureFormat.Rgba16161616] = new( "RGBA16161616", 7, 8, Deep: true ),
		[TextureFormat.R16F] = new( "R16F", 8, 2, Deep: true ),
		[TextureFormat.Rg1616F] = new( "RG1616F", 9, 4, Deep: true ),
		[TextureFormat.Rgba16161616F] = new( "RGBA16161616F", 10, 8, Deep: true ),
		[TextureFormat.R32F] = new( "R32F", 11, 4, Deep: true ),
		[TextureFormat.Rg3232F] = new( "RG3232F", 12, 8, Deep: true ),
		[TextureFormat.Rgb323232F] = new( "RGB323232F", 13, 12, Deep: true ),
		[TextureFormat.Rgba32323232F] = new( "RGBA32323232F", 14, 16, Deep: true ),
	};

	/// <summary>Headers of textures that hold a PNG or JPEG file have one of these. The second of each says it stands in for DXT5.</summary>
	public const byte JpegId = 15, PngId = 16, JpegDxt5Id = 17, PngDxt5Id = 18;

	/// <summary>The format with a name, whatever its case.</summary>
	public static TextureFormat Parse( string name )
	{
		foreach ( var (format, info) in formats )
		{
			if ( string.Equals( info.Name, name, StringComparison.OrdinalIgnoreCase ) ) return format;
		}
		return TextureFormat.Unknown;
	}

	extension( TextureFormat format )
	{
		public string Name => formats.TryGetValue( format, out var info ) ? info.Name : "UNKNOWN";

		public byte Id => formats[format].Id;

		/// <summary>Stands for a format the engine has no textures in, but one that can take its place can be asked for.</summary>
		public bool IsUnstorable => format.Id == 0;

		public bool IsBlocks => formats[format].Blocks;

		public bool IsDeep => formats[format].Deep;

		/// <summary>Bytes of a texel, or of a block of 4x4.</summary>
		public int UnitBytes => formats[format].Bytes;

		/// <summary>Bytes of an image of this size.</summary>
		public int Bytes( int width, int height, int depth = 1 ) => format.IsBlocks
			? checked((width + 3) / 4 * ((height + 3) / 4) * depth * format.UnitBytes)
			: checked(width * height * depth * format.UnitBytes);

		/// <summary>The same picture without block compression, for textures that ask for none.</summary>
		public TextureFormat Uncompressed => format switch
		{
			TextureFormat.Bc6h => TextureFormat.Rgba16161616F,
			_ => format.IsBlocks ? TextureFormat.Rgba8888 : format,
		};

		/// <summary>BC7 in place of the older block formats.</summary>
		public TextureFormat Finest => format is TextureFormat.Dxt1 or TextureFormat.Dxt1Alpha or TextureFormat.Dxt3 or TextureFormat.Dxt5
			or TextureFormat.Dxt5Normal or TextureFormat.Ati1 or TextureFormat.Ati2 ? TextureFormat.Bc7 : format;
	}
}
