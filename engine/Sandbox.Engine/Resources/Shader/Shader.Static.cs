namespace Sandbox;

public partial class Shader
{
	// One Shader per path while anything holds it, as one native resource stood for each before
	static readonly Dictionary<string, WeakReference<Shader>> loaded = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The path a shader is known by: <c>shaders/foo.shader</c> for <c>shaders/foo.shader_c</c>, <c>/shaders/foo.shader</c>
	/// or <c>shaders/foo</c>. An engine shader named by its path from before it moved into a folder by role is known by
	/// where it is now (<see cref="Borealis.Source2.Shaders.ShaderAliases.Moved"/>).
	/// </summary>
	internal static string NormalizePath( string path )
	{
		path = FixPath( path );
		if ( path.Length > 0 && string.IsNullOrEmpty( System.IO.Path.GetExtension( path ) ) ) path += ".shader";
		return Borealis.Source2.Shaders.ShaderAliases.ResolveMoved( path );
	}

	static void Forget( Shader shader )
	{
		lock ( loaded )
		{
			if ( shader.ResourcePath is { } path && loaded.TryGetValue( path, out var weak ) && (!weak.TryGetTarget( out var held ) || held == shader) )
				loaded.Remove( path );
		}
	}

	/// <summary>
	/// The shader at <paramref name="path"/>, made once and kept while anything holds it. Null on a dedicated server, which
	/// draws nothing.
	/// </summary>
	internal static Shader Find( string path, Guid? guid = null )
	{
		if ( Application.IsDedicatedServer ) return null;

		path = NormalizePath( path );
		if ( path.Length == 0 ) return null;

		lock ( loaded )
		{
			if ( loaded.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var known ) && known.IsValid ) return known;

			var shader = new Shader( path, guid );
			loaded[path] = new WeakReference<Shader>( shader );
			return shader;
		}
	}

	/// <summary>
	/// Load a shader by file path.
	/// </summary>
	/// <param name="filename">The file path to load as a shader.</param>
	/// <returns>The loaded shader, or null</returns>
	public static Shader Load( string filename ) => Load( (ResourceId)filename );

	internal static Shader Load( ResourceId id )
	{
		ThreadSafe.AssertIsMainThread();

		var guid = id.Guid;
		if ( Game.Resources.TryGetNative<Shader>( ref id, out var resource ) )
			return resource;

		return Find( id.ResolvePath(), guid );
	}
}
