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

	internal static unsafe Texture Create( string name, bool anonymous, TextureBuilder builder, IntPtr data, int dataSize, TextureMipSource source = null )
	{
		var config = builder._config.GetWithFixes();
		config.m_nImageFormat.ThrowIfInvalid();

		var made = DescriptionOf( config, dataSize, source is not null );
		if ( !CanMake( config, made, data, dataSize, out var problem ) )
		{
			Log.Warning( $"Texture.Create: {problem}" );
			return null;
		}

		var key = NameKey( string.IsNullOrEmpty( name ) ? "unnamed" : name );
		if ( !anonymous )
		{
			lock ( Named.Textures )
			{
				if ( NamedTexture( key ) is { } existing ) return existing;
			}
		}

		var result = new Texture( key ) { CreatedMultisample = config.m_nMultisampleType, MadeAtRunTime = true };
		if ( source is not null || anonymous || !IsCompiledName( name ) || result.FileDescription is null )
		{
			result._desc = made;
			result.gotdesc = true;
			result.describedAtCreation = true;
		}

		result.InitialColor = builder._initialColor ?? Color.Transparent;
		if ( source is not null ) TextureServices.InitializeStream( result, source );
		else if ( data != IntPtr.Zero && dataSize > 0 ) result.InitialPixels = new ReadOnlySpan<byte>( (void*)data, dataSize ).ToArray();

		// Publish only after the initial read succeeds. Never call user code under the cache lock.
		if ( !anonymous )
		{
			lock ( Named.Textures )
			{
				if ( NamedTexture( key ) is { } winner ) return winner;
				Named.Textures[key] = new WeakReference<Texture>( result );
			}
		}
		if ( !string.IsNullOrWhiteSpace( name ) ) result.RegisterWeakResourceId( name );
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

	static Texture NamedTexture( string key )
	{
		if ( Named.Textures.TryGetValue( key, out var weak ) && weak.TryGetTarget( out var known ) && known.IsValid ) return known;
		if ( IsCompiledName( key ) && Find( key.EndsWith( "_c" ) ? key[..^2] : key ) is { IsValid: true } loaded ) return loaded;
		return null;
	}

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
