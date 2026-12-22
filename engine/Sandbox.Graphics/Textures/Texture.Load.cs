namespace Sandbox;

public partial class Texture
{
	/// <summary>The material and parameter a texture with no path of its own came from .</summary>
	internal readonly record struct MaterialOrigin( string Material, string Parameter );

	/// <summary>Where textures read from materials came from, for the Borealis.Vulkan device, which reads them by path.</summary>
	internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture, object> MaterialOrigins = new();


	internal static Texture FromDescription( string name, Guid guid, bool error ) => new( name, guid ) { loadedAsError = error };
	static Texture LoadInternal( BaseFileSystem filesystem, string path, bool warnOnMissing = true ) => TextureServices.Load( filesystem, path, warnOnMissing );
	internal static Texture TryToLoad( BaseFileSystem filesystem, string path, bool warnOnMissing = true ) => TextureServices.TryLoad( filesystem, path, warnOnMissing );
	internal static Texture Load( ResourceId id, bool warnOnMissing = true ) => TextureServices.LoadResource( id, warnOnMissing );
	internal static Texture LoadCompiled( string path, Guid guid ) => TextureServices.LoadCompiled( path, guid );
	internal static void Hotload( BaseFileSystem filesystem, string path ) => TextureServices.Hotload( filesystem, path );
	/// <summary>Load a texture by path or URL using the current host's filesystem.</summary>
	public static Texture Load( string path_or_url, bool warnOnMissing = true ) => LoadInternal( TextureServices.FileSystem(), path_or_url, warnOnMissing );
	/// <summary>Find an already loaded texture.</summary>
	public static Texture Find( string filepath ) => TextureServices.Find( filepath );
	/// <inheritdoc cref="LoadAvatar(long, int)"/>
	public static Texture LoadAvatar( string steamid, int size ) => LoadAvatar( long.Parse( steamid ), size );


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
		return LoadFromFileSystemAsync( filepath, TextureServices.FileSystem(), warnOnMissing );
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
		var ct = TextureServices.CancellationToken();

		var t = LoadInternal( filesystem, filepath, warnOnMissing );
		if ( t == null ) return null;

		await t.WhenLoaded( ct );

		return t;
	}
}
