using Borealis.Slang;
using System;
using System.IO;
using System.Text.Json;

namespace Editor;

/// <summary>
/// Input textures: each is an image, a constant colour or a constant value, written as the native material editor wrote
/// them (<see cref="MaterialSchema.ColourText"/>), so an edit back to what a material had makes the same textures. Image
/// settings (clamping, compression, mips, size, brightness) are the image's own, in its <c>.meta</c>, which the texture
/// compiler reads: they change every texture made from the image, in every material.
/// </summary>
public sealed partial class MaterialSession
{
	/// <summary>What an image setting holds.</summary>
	public enum ImageSettingKind { Bool, Int, Float }

	/// <summary>A setting the texture compiler reads from an image's <c>.meta</c>: its key there, its name, kind and default.</summary>
	public sealed record ImageSetting( string Key, string Title, ImageSettingKind Kind, float Default, string Description );

	/// <summary>The image settings an input's image offers, as the native material editor offered them.</summary>
	public static IReadOnlyList<ImageSetting> ImageSettings { get; } =
	[
		new( "clampu", "Clamp U", ImageSettingKind.Bool, 0, "Clamp rather than repeat across U" ),
		new( "clampv", "Clamp V", ImageSettingKind.Bool, 0, "Clamp rather than repeat across V" ),
		new( "clampw", "Clamp W", ImageSettingKind.Bool, 0, "Clamp rather than repeat across W (volume textures)" ),
		new( "nocompress", "No Compression", ImageSettingKind.Bool, 0, "Keep the texture uncompressed" ),
		new( "nomip", "No Mips", ImageSettingKind.Bool, 0, "Make no smaller mips" ),
		new( "nolod", "No LOD", ImageSettingKind.Bool, 0, "Never drop the largest mips to save memory" ),
		new( "maxres", "Max Size", ImageSettingKind.Int, 0, "The largest the texture is made, in texels a side; 0 for the image's own size" ),
		new( "legacy_source1_inverted_normal", "Inverted Normals (-Y)", ImageSettingKind.Bool, 0, "The image's normals point down Y, as Source 1's did" ),
		new( "brightness", "Brightness", ImageSettingKind.Float, 1, "Each texel's colour is scaled by this" ),
		new( "brightness_offset", "Brightness Offset", ImageSettingKind.Float, 0, "Added to each texel's colour after scaling" ),
	];

	/// <summary>A texture the material's inputs are packed into, the file it's made as, and that texture once compiled.</summary>
	public sealed record PackState( MaterialSchema.Pack Pack, string Path, Texture Texture );

	// The kind each input was last switched to, where its value alone can't say (an image wanted for an unset input, a grey
	// colour), and each input's last image, which switching back to an image takes up again
	readonly Dictionary<string, MaterialSchema.InputKind> chosenKinds = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, string> lastImages = new( StringComparer.OrdinalIgnoreCase );

	// Images whose settings changed: the textures made from them are compiled again a moment after the last change
	readonly HashSet<string> settingsImages = new( StringComparer.OrdinalIgnoreCase );
	bool settingsPending;
	RealTimeSince sinceSettingsEdit;

	/// <summary>Whether a compile waits on the last edits: a texture, shader or attribute edit, or an image's settings.</summary>
	public bool CompilePending => compilePending || settingsPending;

	// Bumped by every compile, which can make the packs' textures
	int texturesMade;
	List<PackState> packs;
	string packsKey;

	/// <summary>
	/// What an input is now: nothing set, an image, a colour or a value. An input switched to an image shows as one before an
	/// image is picked, and a grey switched to a colour stays a colour.
	/// </summary>
	public MaterialSchema.InputKind GetTextureKind( MaterialSchema.Property property )
	{
		var kind = Schema?.KindOf( property.Name, GetTexture( property ) ) ?? MaterialSchema.InputKind.Default;
		if ( !chosenKinds.TryGetValue( property.Name, out var chosen ) ) return kind;
		if ( kind == MaterialSchema.InputKind.Default && chosen == MaterialSchema.InputKind.Image ) return chosen;
		if ( kind == MaterialSchema.InputKind.Value && chosen == MaterialSchema.InputKind.Colour ) return chosen;
		return kind;
	}

	/// <summary>
	/// Switch an input to an image (its last one, else none until one is picked), a colour or a value (the constant it has,
	/// else the shader's default), as one undo step.
	/// </summary>
	public void SetTextureKind( MaterialSchema.Property property, MaterialSchema.InputKind kind )
	{
		var now = GetTextureKind( property );
		if ( now == kind ) return;

		if ( now == MaterialSchema.InputKind.Image && GetTexture( property ) is { Length: > 0 } image ) lastImages[property.Name] = image;
		var constant = GetTextureConstant( property );
		chosenKinds[property.Name] = kind;

		switch ( kind )
		{
			case MaterialSchema.InputKind.Image: SetTexture( property, lastImages.GetValueOrDefault( property.Name ) ); break;
			case MaterialSchema.InputKind.Colour: SetTextureColour( property, new Color( constant.x, constant.y, constant.z, constant.w ) ); break;
			case MaterialSchema.InputKind.Value: SetTextureValue( property, constant.x ); break;
			default: SetTexture( property, null ); break;
		}

		// The kind changed even where the text didn't (an unset input switched to an image)
		Version++;
		Changed?.Invoke();
	}

	/// <summary>An input's constant: the colour or value the material sets, else the shader's default.</summary>
	public Vector4 GetTextureConstant( MaterialSchema.Property property )
	{
		var value = GetTexture( property );
		var v = value is { Length: > 0 } && value.TrimStart()[0] == '[' ? VmatSource.Vector( value ) : property.Default;
		return new Vector4( v[0], v[1], v[2], v[3] );
	}

	/// <summary>Set an input to a constant colour, quantized to 8 bits as the native editor wrote one. Edits of one <paramref name="group"/> are one undo step.</summary>
	public void SetTextureColour( MaterialSchema.Property property, Color colour, string group = null )
	{
		EndLive();
		chosenKinds[property.Name] = MaterialSchema.InputKind.Colour;
		Document.Set( property.Name, MaterialSchema.ColourText( colour.r, colour.g, colour.b, colour.a ), group: group, name: $"Change {MaterialSchema.DisplayName( property.Name )}" );
	}

	/// <summary>Set an input to a constant value, grey. Edits of one <paramref name="group"/> are one undo step.</summary>
	public void SetTextureValue( MaterialSchema.Property property, float value, string group = null )
	{
		EndLive();
		chosenKinds[property.Name] = MaterialSchema.InputKind.Value;
		Document.Set( property.Name, MaterialSchema.ValueText( value ), group: group, name: $"Change {MaterialSchema.DisplayName( property.Name )}" );
	}

	/// <summary>
	/// The images beside an input's image that other inputs read, by the file ending each input is named with: for
	/// <c>rock_color.png</c>, <c>rock_normal.png</c> for the normal input. Only inputs with no image of their own.
	/// </summary>
	public IReadOnlyList<(MaterialSchema.Property Input, string File)> FindSiblings( MaterialSchema.Property property )
	{
		if ( Schema is null || property.Texture is null || GetTextureKind( property ) != MaterialSchema.InputKind.Image ) return [];
		if ( AssetSystem.FindByPath( GetTexture( property ) ?? "" ) is not { AbsolutePath: { } absolute } ) return [];

		var inputs = Schema.Properties.Where( p => p.Kind == MaterialSchema.PropertyKind.Texture && p.Texture?.FileEnding is { Length: > 0 } ).ToList();
		var stem = Path.GetFileNameWithoutExtension( absolute );

		// Its own ending first, then the others', longest first (metalnessmask before mask)
		string baseName = null;
		foreach ( var ending in inputs.Select( p => p.Texture.FileEnding ).OrderByDescending( e => e.Equals( property.Texture.FileEnding, StringComparison.OrdinalIgnoreCase ) ).ThenByDescending( e => e.Length ) )
		{
			if ( stem.Length <= ending.Length + 1 || !stem.EndsWith( "_" + ending, StringComparison.OrdinalIgnoreCase ) ) continue;
			baseName = stem[..^(ending.Length + 1)];
			break;
		}

		var folder = Path.GetDirectoryName( absolute );
		if ( baseName is null || folder is null || !Directory.Exists( folder ) ) return [];

		var found = new List<(MaterialSchema.Property, string)>();
		foreach ( var input in inputs )
		{
			if ( input.Name == property.Name ) continue;
			if ( GetTextureKind( input ) == MaterialSchema.InputKind.Image && !string.IsNullOrWhiteSpace( GetTexture( input ) ) ) continue;

			var match = Directory.EnumerateFiles( folder, $"{baseName}_{input.Texture.FileEnding}.*" )
				.Select( AssetSystem.FindByPath )
				.FirstOrDefault( a => a is not null && a.AssetType == AssetType.ImageFile );
			if ( match is not null ) found.Add( (input, match.RelativePath) );
		}

		return found;
	}

	/// <summary>Set each input <see cref="FindSiblings"/> finds to its image, as one undo step; how many were set.</summary>
	public int AutoFill( MaterialSchema.Property property )
	{
		var siblings = FindSiblings( property );
		if ( siblings.Count == 0 ) return 0;

		EndLive();
		Document.EndUndoGroup();
		var name = $"Fill inputs beside {Path.GetFileName( GetTexture( property ) )}";
		foreach ( var (input, file) in siblings )
		{
			chosenKinds.Remove( input.Name );
			Document.Set( input.Name, file, group: "autofill", name: name );
		}

		Document.EndUndoGroup();
		return siblings.Count;
	}

	/// <summary>An image's setting (relative path): what its <c>.meta</c> has, else the setting's default.</summary>
	public static float GetImageSetting( string image, ImageSetting setting )
	{
		if ( string.IsNullOrWhiteSpace( image ) || AssetSystem.FindByPath( image )?.MetaData?.GetElement( setting.Key ) is not { } value ) return setting.Default;
		return value.ValueKind switch
		{
			JsonValueKind.Number => value.GetSingle(),
			JsonValueKind.True => 1,
			JsonValueKind.False => 0,
			_ => setting.Default,
		};
	}

	/// <summary>Whether the image's <c>.meta</c> sets any of <see cref="ImageSettings"/>.</summary>
	public static bool HasImageSettings( string image ) => ImageSettings.Any( s => GetImageSetting( image, s ) != s.Default );

	/// <summary>
	/// Set an image's setting in its <c>.meta</c> (a default takes it out, as the native editor wrote only what differs). Not an
	/// undo step: it's the image's, shared by every material reading it. The textures this material makes from the image are
	/// compiled again a moment after the last change.
	/// </summary>
	public void SetImageSetting( string image, ImageSetting setting, float value )
	{
		if ( AssetSystem.FindByPath( image ?? "" )?.MetaData is not { } meta ) return;
		if ( GetImageSetting( image, setting ) == value ) return;

		if ( value == setting.Default ) meta.Set<object>( setting.Key, null );
		else if ( setting.Kind == ImageSettingKind.Float ) meta.Set( setting.Key, value );
		else meta.Set( setting.Key, (int)MathF.Round( value ) );

		settingsImages.Add( image.Replace( '\\', '/' ) );
		settingsPending = true;
		sinceSettingsEdit = 0;
		Version++;
		Changed?.Invoke();
	}

	/// <summary>
	/// The textures made from images whose settings changed, compiled again: their names are a hash of what they're made from,
	/// which a setting isn't part of, so the material's own compile would take them as they are.
	/// </summary>
	void CompileSettingsNow()
	{
		settingsPending = false;
		var images = settingsImages.ToArray();
		settingsImages.Clear();

		if ( SlangMaterialCompiler.Describe( Document.Text, Asset.AbsolutePath, Asset.RelativePath ) is not var (compiled, root) ) return;
		foreach ( var texture in compiled.Generated )
		{
			if ( !Array.Exists( images, i => texture.Definition.Contains( $"\"m_fileName\" \"string\" \"{i}\"", StringComparison.OrdinalIgnoreCase ) ) ) continue;
			if ( AssetSystem.CompileResource( Path.Combine( root, texture.Path ), texture.Definition ) ) Material.ReloadTextureFile( texture.Path );
		}

		TexturesMade();
	}

	/// <summary>Moves on when texture content may have changed, even under the same path.</summary>
	internal int TextureVersion => texturesMade;

	/// <summary>A compile made textures: the packs' are read again.</summary>
	void TexturesMade()
	{
		texturesMade++;
		Version++;
		Changed?.Invoke();
	}

	/// <summary>
	/// The textures the material's inputs are packed into as edited, each with the file it's made as and the texture, once a
	/// compile has made it. Read again when an input, a feature or the shader changes, or a compile makes textures.
	/// </summary>
	public IReadOnlyList<PackState> Packs
	{
		get
		{
			if ( Schema is null ) return [];

			var key = new System.Text.StringBuilder().Append( Document.Shader ).Append( '|' ).Append( texturesMade );
			foreach ( var (feature, value) in Document.Features ) key.Append( '|' ).Append( feature ).Append( '=' ).Append( value );
			foreach ( var property in Schema.Properties ) if ( property.Kind == MaterialSchema.PropertyKind.Texture ) key.Append( '|' ).Append( GetTexture( property ) );
			var text = key.ToString();
			if ( packs is not null && packsKey == text ) return packs;

			packsKey = text;
			packs = new();
			var described = SlangMaterialCompiler.Describe( Document.Text, Asset.AbsolutePath, Asset.RelativePath );
			foreach ( var pack in Schema.Packs )
			{
				var path = described?.Compiled.Variables.FirstOrDefault( v => v.Name == pack.Name ).Path;
				var texture = path is not null && FileSystem.Mounted?.FileExists( path + "_c" ) == true ? Texture.Load( path ) : null;
				packs.Add( new PackState( pack, path, texture is { IsValid: true } ? texture : null ) );
			}

			return packs;
		}
	}

	/// <summary>A texture's GPU memory, every mip and face.</summary>
	public static long TextureBytes( Texture texture )
	{
		if ( texture is null ) return 0;
		var bits = texture.ImageFormat switch
		{
			ImageFormat.DXT1 or ImageFormat.DXT1_ONEBITALPHA or ImageFormat.ATI1N => 4,
			ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.DXT5_NM or ImageFormat.BC6H or ImageFormat.BC7 or ImageFormat.ATI2N => 8,
			ImageFormat.A8 or ImageFormat.I8 => 8,
			ImageFormat.RGBA16161616F or ImageFormat.RGBA16161616 => 64,
			ImageFormat.RGBA32323232F => 128,
			_ => 32,
		};

		var compressed = texture.ImageFormat is ImageFormat.DXT1 or ImageFormat.DXT1_ONEBITALPHA or ImageFormat.ATI1N
			or ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.DXT5_NM or ImageFormat.BC6H or ImageFormat.BC7 or ImageFormat.ATI2N;
		long total = 0;
		int w = texture.Width, h = texture.Height, faces = Math.Max( 1, texture.Depth );
		for ( int mip = 0; mip < Math.Max( 1, texture.Mips ); mip++ )
		{
			var width = Math.Max( 1, w >> mip );
			var height = Math.Max( 1, h >> mip );
			total += compressed ? (long)((width + 3) / 4) * ((height + 3) / 4) * (bits * 2) : (long)width * height * bits / 8;
		}

		return total * faces;
	}

	/// <summary>Bytes as KB or MB.</summary>
	public static string FormatBytes( long bytes ) => bytes >= 1024 * 1024 ? $"{bytes / (1024f * 1024f):0.0} MB" : $"{bytes / 1024f:0} KB";
}
