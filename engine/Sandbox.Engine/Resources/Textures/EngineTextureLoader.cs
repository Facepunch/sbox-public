using NativeEngine;
using static Sandbox.Texture;
using Sandbox.Engine;
using Sandbox.Mounting;
using Sandbox.Resources;
using System.Runtime.CompilerServices;

namespace Sandbox;

internal static class EngineTextureLoader
{
	// The same image path can name different files in two caller-supplied filesystems.
	static readonly ConditionalWeakTable<BaseFileSystem, WeakDictionary<string, Texture>> fileImages = new();

	/// <summary>Textures something native handed over (a material's), by the resource name they have there.</summary>
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<Texture>> nativeHeld = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The texture something native holds (a material's parameter, a native attribute set's value), as the glue describes it: the
	/// compiled file's resource name (empty for one with none, found again by <paramref name="id"/>), its GUID and state (0 no
	/// texture, 1 loaded, 2 the error texture). A managed texture of that file, found again by its name: no handle crosses over.
	/// </summary>
	static Texture FromNative( string name, Guid guid, int state, long id )
	{
		if ( state == 0 ) return default;

		var key = string.IsNullOrEmpty( name ) ? $"#{id}" : name;
		if ( FindNativeHeld( key ) is { } known )
			return known;

		var texture = Texture.FromDescription( string.IsNullOrEmpty( name ) ? null : name, guid, state == 2 );
		nativeHeld[key] = new WeakReference<Texture>( texture );
		return texture;
	}

	static Texture FindNativeHeld( ReadOnlySpan<char> key )
	{
		if ( nativeHeld.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue( key, out var weak )
			&& weak.TryGetTarget( out var known ) && known.IsValid )
			return known;

		return null;
	}

	/// <summary>A native material's texture parameter <paramref name="param"/> (see <see cref="FromNative(string, Guid, int, long)"/>).</summary>
	internal static unsafe Texture FromMaterial( IMaterial material, string param )
	{
		// Empty parameters are reserved for FromMaterialFirst.
		if ( material.IsNull || string.IsNullOrEmpty( param ) ) return default;

		const int nameBufferCapacity = 256;
		Span<byte> utf8 = stackalloc byte[nameBufferCapacity];
		int length;
		fixed ( byte* buffer = utf8 )
			length = NativeGlue.Resources.GetMaterialTextureName( material, param, (IntPtr)buffer, utf8.Length );

		if ( length < 0 ) return default;
		if ( length > 0 && length <= utf8.Length )
		{
			// UTF-8 has no more UTF-16 characters than bytes. Look up by the same name, without allocating it on a hit.
			Span<char> characters = stackalloc char[nameBufferCapacity];
			var characterCount = System.Text.Encoding.UTF8.GetChars( utf8[..length], characters );
			var name = characters[..characterCount];
			if ( FindNativeHeld( name ) is { } known )
				return known;
		}

		// Miss, unnamed texture or long name. Use one complete description in case the material changed.
		var fullName = NativeGlue.Resources.GetMaterialTexture( material, param, out var guid, out var state, out var id );
		return FromNative( fullName, guid, state, id );
	}

	/// <summary>The texture a native attribute set holds for <paramref name="token"/> (see <see cref="FromNative(string, Guid, int, long)"/>).</summary>
	internal static Texture FromAttributes( CRenderAttributes attributes, StringToken token )
	{
		if ( attributes.IsNull ) return default;
		var name = NativeGlue.Resources.GetAttributeTexture( attributes, token, out var guid, out var state, out var id );
		return FromNative( name, guid, state, id );
	}

	/// <summary>
	/// A native material's first texture, knowing the compiled file it was loaded from by that file's path, as
	/// <see cref="Load(string, bool)"/> would: a device that reads textures by path (Borealis.Vulkan) can read it.
	/// </summary>
	internal static Texture FromMaterialFirst( IMaterial material )
	{
		if ( material.IsNull ) return default;
		var name = NativeGlue.Resources.GetMaterialTexture( material, "", out var guid, out var state, out var id );
		var texture = FromNative( name, guid, state, id );
		if ( texture is null || !string.IsNullOrEmpty( texture.ResourcePath ) ) return texture;

		if ( string.IsNullOrEmpty( name ) ) return texture;
		if ( name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) name = name[..^2];
		if ( name.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) ) texture.RegisterWeakResourceId( name, texture.SourceGuid );
		return texture;
	}

	internal static Texture ReloadBakedTexture( string filename )
	{
		var path = Resource.FixPath( filename );
		g_pResourceSystem.ReloadResource( path );

		// A scene may have referenced this file before its first successful bake.
		// The native reload doesn't replace a cached managed error texture.
		var saved = Texture.Load( path );
		if ( saved is { IsError: true } )
			saved.TryReload( GlobalContext.Current.FileMount, path );

		if ( !saved.IsValid() || saved.IsError )
			throw new InvalidOperationException( $"Could not load baked texture '{path}'." );

		saved.RefreshNativeDescription();
		return saved;
	}

	/// <summary>
	/// A compiled texture, as the resource system finds it by <paramref name="path"/> (and <paramref name="guid"/>, if it's
	/// known): it compiles one in the editor, follows a GUID to a moved file, and says when there's no such texture (an error
	/// texture, as before). The texture is managed only: its description comes from the file, which the drawing device reads.
	/// </summary>
	internal static Texture LoadCompiled( string path, Guid guid )
	{
		var name = NativeGlue.Resources.LoadTexture( path, guid, out var found, out var state );
		if ( state == 0 ) return null;

		if ( string.IsNullOrEmpty( name ) ) name = path;
		if ( name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) name = name[..^2];
		return Texture.FromDescription( name, found, state == 2 );
	}

	/// <summary>
	/// Try to load a texture from given filesystem, by filename.
	/// </summary>
	[System.Obsolete( "Use Texture.Load or Texture.LoadFromFileSystem" )]
	public static Texture Load( BaseFileSystem filesystem, string filepath, bool warnOnMissing = true )
	{
		return LoadInternal( filesystem, filepath, warnOnMissing );
	}

	/// <summary>
	/// Try to load a texture from given filesystem, by filename.
	/// </summary>
	public static Texture LoadFromFileSystem( string filepath, BaseFileSystem filesystem, bool warnOnMissing = true )
	{
		return LoadInternal( filesystem, filepath, warnOnMissing );
	}

	/// <summary>
	/// All the helpers should flow through this to actually load
	/// </summary>
	internal static Texture LoadInternal( BaseFileSystem filesystem, string filepath, bool warnOnMissing = true )
	{
		if ( Application.IsShuttingDown ) return null;
		//if ( Host.IsUnitTest ) return null;
		if ( string.IsNullOrWhiteSpace( filepath ) ) return null;

		filepath = filepath.Replace( ".vtex_c", ".vtex" );

		if ( Sandbox.Mounting.Directory.TryLoad( filepath, out object model ) && model is Texture m )
			return m;

		if ( !TextureLoader.ImageUrl.IsAppropriate( filepath ) && !TextureLoader.ImageDataUri.IsAppropriate( filepath ) )
			filepath = filepath.NormalizeFilename( false );

		if ( filepath.StartsWith( '/' ) )
			filepath = filepath[1..];

		if ( filesystem is not null && filesystem != GlobalContext.Current.FileMount && !filepath.Contains( ':' ) && TextureLoader.Image.IsAppropriate( filepath ) )
		{
			var cache = fileImages.GetOrCreateValue( filesystem );
			if ( cache.TryGetValue( filepath, out var cached ) && cached.IsValid() )
				return cached;

			var image = TryToLoad( filesystem, filepath, warnOnMissing );
			if ( image is null ) return null;

			image.SetResourceIdentity( filepath, image.SourceGuid );
			cache.Set( filepath, image );
			return image;
		}

		if ( Find( filepath ) is Texture existing )
			return existing;

		var tex = TryToLoad( filesystem, filepath, warnOnMissing );
		if ( tex == null )
			return null;

		if ( !TextureLoader.ImageDataUri.IsAppropriate( filepath ) )
			tex.RegisterWeakResourceId( filepath, tex.SourceGuid );

		return tex;
	}


	/// <summary>
	/// Try to load a texture.
	/// </summary>
	public static Texture Load( string path_or_url, bool warnOnMissing = true ) => LoadInternal( GlobalContext.Current.FileMount, path_or_url, warnOnMissing );

	internal static Texture Load( ResourceId id, bool warnOnMissing = true )
	{
		ThreadSafe.AssertIsMainThread();

		// Outside the editor a reference with a path loads that path, as a path-only reference does
		if ( id.Guid is Guid guid && !id.IsPathAuthoritative )
		{
			if ( Game.Resources.TryGetNative<Texture>( ref id, out var resource ) )
				return resource;

			var texture = LoadCompiled( id.Path, id.Guid ?? Guid.Empty );
			texture?.RegisterWeakResourceId( texture.SourceName ?? id.Path, guid );
			return texture;
		}

		return LoadInternal( GlobalContext.Current.FileMount, id.Path, warnOnMissing );
	}

	/// <summary>
	/// Load avatar image of a Steam user (with a certain size if supplied).
	/// </summary>
	/// <param name="steamid">The SteamID of the user to load the avatar of.</param>
	/// <param name="size">The size of the avatar (Can be 32, 64, or 128. Defaults to 64 and rounds input to nearest of the three).</param>
	/// <returns>The avatar texture</returns>
	public static Texture LoadAvatar( long steamid, int size = 64 )
	{
		// Small Avatar (32x32)
		if ( size < 48 )
		{
			return Load( $"avatarsmall:{steamid}", false );
		}
		if ( size < 96 )
		{
			return Load( $"avatar:{steamid}", false );
		}

		return Load( $"avatarbig:{steamid}", false );
	}

	/// <inheritdoc cref="LoadAvatar(long, int)"/>
	public static Texture LoadAvatar( string steamid, int size ) => LoadAvatar( long.Parse( steamid ), size );



	internal static void Hotload( BaseFileSystem filesystem, string filepath )
	{
		if ( TextureLoader.SvgLoader.IsAppropriate( filepath ) )
		{
			// SVGs can have query parameters appended to them, find the ones
			// that match and reload with the same parameters
			var svgPath = filepath.TrimStart( '/' );
			foreach ( var svgTarget in Game.Resources.FindWeakByPathPrefix<Texture>( svgPath ).ToArray() )
			{
				svgTarget.TryReload( filesystem, svgTarget.ResourcePath );
			}

			return;
		}

		if ( Game.Resources.Get<Texture>( filepath ) is { } existing )
			existing.TryReload( filesystem, existing.ResourcePath );
	}

	internal static Texture TryToLoad( BaseFileSystem filesystem, string filepath, bool warnOnMissing = true )
	{
		if ( Application.IsUnitTest && !Graphics.IsAvailable )
			return null;

		// if no filesystem provided
		filesystem ??= GlobalContext.Current.FileMount;

		// The menu and its loading screen only draw their pictures. A game can read its own back or write to them.
		var compress = GlobalContext.Current == GlobalContext.Menu;

		// Load the Workshop item's thumbnail through Steam.
		if ( filepath.StartsWith( "workshop://", StringComparison.Ordinal ) )
			return TextureLoader.WorkshopThumbnail.Load( filepath, warnOnMissing, compress );

		// Project menu artwork is available before the game's assets are mounted. Keep the
		// qualified path as the texture's identity, but read the image from that project's folder.
		if ( filepath.StartsWith( "project:" ) )
		{
			var separator = filepath.IndexOf( '/' );
			if ( separator < 0 ) return null;

			var project = Project.FindByIdent( filepath[8..separator] );
			var image = filepath[(separator + 1)..];
			if ( project?.FileSystem is null || image.Contains( ':' ) || image.Split( '/' ).Contains( ".." ) ) return null;

			if ( image.EndsWith( ".mp4", StringComparison.OrdinalIgnoreCase ) )
				return TextureLoader.VideoTextureLoader.Load( project.FileSystem, image, warnOnMissing, filepath );

			if ( TextureLoader.SvgLoader.IsAppropriate( image ) )
				return TextureLoader.SvgLoader.Load( project.FileSystem, image, warnOnMissing );

			return TextureLoader.Image.IsAppropriate( image )
				? TextureLoader.Image.Load( project.FileSystem, image, warnOnMissing, compress: true )
				: null;
		}

		// A thumbnail request may end in an image extension such as .svg or .png.
		if ( TextureLoader.ThumbLoader.IsAppropriate( filepath ) )
			return TextureLoader.ThumbLoader.Load( filepath, compress );

		if ( TextureLoader.SvgLoader.IsAppropriate( filepath ) )
		{
			return TextureLoader.SvgLoader.Load( filesystem, filepath, warnOnMissing );
		}

		//
		// Video Texture loader
		//
		if ( TextureLoader.VideoTextureLoader.IsAppropriate( filepath ) )
		{
			return TextureLoader.VideoTextureLoader.Load( filesystem, filepath, warnOnMissing );
		}

		//
		// Image Url loader
		//
		if ( TextureLoader.ImageUrl.IsAppropriate( filepath ) )
		{
			return TextureLoader.ImageUrl.Load( filepath, warnOnMissing, compress );
		}

		//
		// Data URI loader
		//
		if ( TextureLoader.ImageDataUri.IsAppropriate( filepath ) )
		{
			return TextureLoader.ImageDataUri.Load( filepath, warnOnMissing );
		}

		//
		// Image loader
		//
		if ( TextureLoader.Image.IsAppropriate( filepath ) )
		{
			return TextureLoader.Image.Load( filesystem, filepath, warnOnMissing, compress );
		}

		//
		// Avatar loader
		//
		if ( TextureLoader.Avatar.IsAppropriate( filepath ) )
		{
			return TextureLoader.Avatar.Load( filepath );
		}

		//Precache.Add( filename );

		//
		// Try to load from engine, which will worst case give us an error texture
		//
		ThreadSafe.AssertIsMainThread();
		return LoadCompiled( filepath, Guid.Empty );
	}

	/// <summary>
	/// Load a texture asynchronously. Will return when the texture is loaded and valid.
	/// This is useful when loading textures from the web.
	/// </summary>
	[Obsolete( "Use LoadAsync or LoadFromFileSystemAsync" )]
	public static Task<Texture> LoadAsync( BaseFileSystem filesystem, string filepath, bool warnOnMissing = true )
	{
		return LoadFromFileSystemAsync( filepath, filesystem, warnOnMissing );
	}

	/// <summary>
	/// Load a texture asynchronously. Will return when the texture is loaded and valid.
	/// This is useful when loading textures from the web, or without any big loading hitches.
	/// </summary>
	public static Task<Texture> LoadAsync( string filepath, bool warnOnMissing = true )
	{
		return LoadFromFileSystemAsync( filepath, GlobalContext.Current.FileMount, warnOnMissing );
	}

	/// <summary>
	/// Load a texture asynchronously. Will return when the texture is loaded and valid.
	/// This is useful when loading textures from the web, or without any big loading hitches.
	/// </summary>
	public static async Task<Texture> LoadFromFileSystemAsync( string filepath, BaseFileSystem filesystem, bool warnOnMissing = true )
	{
		// Capture the context's cancellation token now, before awaiting.
		// GlobalContext.Current is AsyncLocal and flows correctly here
		// (before the first await), but may not be correct after awaiting
		// if the scope was disposed by the caller.
		var ct = GlobalContext.Current.CancellationTokenSource?.Token ?? default;

		var t = LoadInternal( filesystem, filepath, warnOnMissing );
		if ( t == null ) return null;

		await t.WhenLoaded( ct );

		return t;
	}

	/// <summary>
	/// Try to get an already loaded texture.
	/// </summary>
	/// <param name="filepath">The filename of the texture.</param>
	/// <returns>The already loaded texture, or null if it was not yet loaded.</returns>
	public static Texture Find( string filepath )
	{
		if ( string.IsNullOrWhiteSpace( filepath ) ) return null;

		if ( !TextureLoader.ImageUrl.IsAppropriate( filepath ) && !TextureLoader.ImageDataUri.IsAppropriate( filepath ) )
			filepath = filepath.NormalizeFilename( false );

		return Game.Resources.Get<Texture>( filepath );
	}
}
