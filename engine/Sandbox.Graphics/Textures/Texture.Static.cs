using NativeEngine;

namespace Sandbox;

public partial class Texture
{
	/// <summary>
	/// 1x1 solid magenta colored texture.
	/// </summary>
	public static Texture Invalid { get; internal set; } = Create( 1, 1 ).WithData( new byte[4] { 255, 0, 255, 255 } ).Finish();

	/// <summary>
	/// 1x1 solid white opaque texture.
	/// </summary>
	public static Texture White { get; internal set; } = Create( 1, 1 ).WithData( new byte[4] { 255, 255, 255, 255 } ).Finish();

	/// <summary>
	/// 1x1 solid black opaque texture.
	/// </summary>
	public static Texture Black { get; internal set; } = Create( 1, 1 ).WithData( new byte[4] { 0, 0, 0, 255 } ).Finish();

	/// <summary>
	/// 1x1 fully transparent texture.
	/// </summary>
	public static Texture Transparent { get; internal set; } = Create( 1, 1 ).WithData( new byte[4] { 128, 128, 128, 0 } ).Finish();

	internal static unsafe Texture Create( string name, bool anonymous, TextureBuilder builder, IntPtr data, int dataSize )
	{
		var config = builder._config.GetWithFixes();
		config.m_nImageFormat.ThrowIfInvalid();

		var made = DescriptionOf( config, dataSize );
		var result = FindOrMake( string.IsNullOrEmpty( name ) ? "unnamed" : name, anonymous, config, made, data, dataSize, out var found );
		if ( !string.IsNullOrWhiteSpace( name ) )
			result?.RegisterWeakResourceId( name );

		if ( result is not null )
		{
			result.CreatedMultisample = config.m_nMultisampleType;
			result.MadeAtRunTime = true;
		}

		// A new texture is described by what it was made with, unless it's named as a compiled file that exists (then by the
		// file); one found by its name keeps its description
		if ( result is not null && !found && !result.gotdesc && (anonymous || !IsCompiledName( name ) || result.FileDescription is null) )
		{
			result._desc = made;
			result.gotdesc = true;
			result.describedAtCreation = true;
		}

		// The drawing device makes its copy from these, and a headless process reads them back; what's drawn makes a copy
		// cleared (InitialColor)
		if ( result is not null )
		{
			result.InitialPixels = data != IntPtr.Zero && dataSize > 0 ? new ReadOnlySpan<byte>( (void*)data, dataSize ).ToArray() : null;
			result.InitialColor = builder._initialColor ?? Color.Transparent;
		}

		return result;
	}

	static bool IsCompiledName( string name ) => !string.IsNullOrEmpty( name )
		&& (name.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ));

	/// <summary>
	/// Textures made at run time with a name (not anonymous), by that name as <see cref="NameKey"/> makes it. In a class of
	/// its own: the static textures above are made before the rest of this class's statics are.
	/// </summary>
	static class Named
	{
		internal static readonly Dictionary<string, WeakReference<Texture>> Textures = new();
	}

	/// <summary>A run-time texture's name as names are compared: <c>:</c> as <c>_</c>, no leading slash, any case.</summary>
	static string NameKey( string name ) => name.Replace( ':', '_' ).TrimStart( '/' ).ToLowerInvariant();

	/// <summary>
	/// The texture made at run time with <paramref name="name"/>: one already made with that name when it isn't
	/// <paramref name="anonymous"/> (<paramref name="found"/>, whatever it was made with), else a new one. Null, with a warning,
	/// for what can't be made: no mips, no usage or scope, a scoped texture that isn't dynamic, a static one with no data, a
	/// render target in a format that can't be drawn to, or data that's neither the top mip nor every mip.
	/// </summary>
	static Texture FindOrMake( string name, bool anonymous, in TextureCreationConfig_t config, in CTextureDesc desc, IntPtr data, int dataSize, out bool found )
	{
		found = false;
		if ( !CanMake( config, desc, data, dataSize, out var problem ) )
		{
			Log.Warning( $"Texture.Create: {problem}" );
			return null;
		}

		var key = NameKey( name );
		Texture texture;
		lock ( Named.Textures )
		{
			if ( !anonymous )
			{
				if ( Named.Textures.TryGetValue( key, out var weak ) && weak.TryGetTarget( out var known ) && known.IsValid )
				{
					found = true;
					return known;
				}

				// A compiled file's texture already loaded by that name
				if ( IsCompiledName( key ) && Find( key.EndsWith( "_c" ) ? key[..^2] : key ) is { IsValid: true } loaded )
				{
					found = true;
					return loaded;
				}
			}

			texture = new Texture( key );
			if ( !anonymous ) Named.Textures[key] = new WeakReference<Texture>( texture );
		}

		return texture;
	}

	/// <summary>Whether a texture can be made with this config and data, else why not.</summary>
	static bool CanMake( in TextureCreationConfig_t config, in CTextureDesc desc, IntPtr data, int dataSize, out string problem )
	{
		problem = config switch
		{
			{ m_nNumMipLevels: <= 0 } => "texture mip count must be greater than zero",
			{ m_nUsage: TextureUsage.TEXTURE_USAGE_INVALID } => "texture usage is unspecified",
			{ m_nScope: TextureScope.TEXTURE_SCOPE_INVALID } => "texture scope is unspecified",
			_ when config.m_nScope != TextureScope.TEXTURE_SCOPE_GLOBAL && config.m_nUsage != TextureUsage.TEXTURE_USAGE_DYNAMIC => "only dynamic textures can have non-global scope",
			_ when config.m_nUsage == TextureUsage.TEXTURE_USAGE_STATIC && (data == IntPtr.Zero || dataSize <= 0) => "cannot create static textures with no data",
			_ when desc.m_nFlags.HasFlag( RuntimeTextureSpecificationFlags.TSPEC_RENDER_TARGET ) && !config.m_nImageFormat.IsRenderTargetFormat() => $"a render target can't have the image format {config.m_nImageFormat}",
			_ => null,
		};

		if ( problem is null && data != IntPtr.Zero )
		{
			var slices = desc.ArrayCount;
			var topMip = slices * TextureDataSize.GetBytes( desc.m_nWidth, desc.m_nHeight, desc.Depth, 1, desc.m_nImageFormat );
			var allMips = slices * TextureDataSize.GetBytes( desc.m_nWidth, desc.m_nHeight, desc.Depth, desc.m_nNumMipLevels, desc.m_nImageFormat );
			if ( dataSize != topMip && (desc.m_nNumMipLevels <= 1 || dataSize != allMips) )
				problem = desc.m_nNumMipLevels > 1
					? $"tried to set texture data with invalid sized data ({dataSize} should have been {topMip}, or {allMips} with all mips)"
					: $"tried to set texture data with invalid sized data ({dataSize} should have been {topMip})";
		}

		return problem is null;
	}

	/// <summary>
	/// The texture let go of what it held: one made again with its name is a new texture.
	/// </summary>
	static void ForgetNamed( Texture texture )
	{
		if ( texture.SourceName is not { } name ) return;
		var key = NameKey( name );
		lock ( Named.Textures )
		{
			if ( Named.Textures.TryGetValue( key, out var weak ) && (!weak.TryGetTarget( out var known ) || ReferenceEquals( known, texture )) )
				Named.Textures.Remove( key );
		}
	}
}
