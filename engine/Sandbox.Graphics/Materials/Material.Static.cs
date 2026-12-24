using System.IO;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>
/// A material. Uses several <see cref="Texture"/>s and a <see cref="Shader"/> with specific settings for more interesting visual effects.
/// </summary>
public sealed partial class Material : Resource
{
	/// <summary>
	/// Initializes all built-in UI materials during startup, before rendering can create an active context.
	/// </summary>
	internal static void Preload()
	{
		RuntimeHelpers.RunClassConstructor( typeof( UI ).TypeHandle );
	}

	/// <summary>
	/// Create a new empty material at runtime.
	/// </summary>
	/// <param name="materialName">Name of the new material.</param>
	/// <param name="shader">Shader that the new material will use.</param>
	/// <param name="anonymous">If false, material can be found by name.</param>
	/// <returns>The new material.</returns>
	public static Material Create( string materialName, string shader, bool anonymous = true )
	{
		// MaterialSystem2.CreateRawMaterial will also assert in native, but let's catch this in managed too.
		ThreadSafe.AssertIsMainThread();

		// Prevent reentrency
		if ( BufferServices.IsDrawing() ) throw new System.Exception( "Material.Create cannot be called during rendering." );

		var material = (MaterialServices.ManagedOnly() || shader.StartsWith( "shaders/ui/", StringComparison.OrdinalIgnoreCase )) ? CreateManaged( shader, materialName ) : MaterialServices.CreateNative( materialName, shader, anonymous );
		if ( material is not null )
		{
			material.MadeFromShader = shader;
			material.IsRuntime = true;
		}
		return material;
	}

	/// <summary>
	/// Create a new empty material at runtime from a shader, which can be an anonymous one from
	/// <see cref="Shader.CompileAsync(string, System.Threading.CancellationToken)"/>.
	/// </summary>
	/// <param name="materialName">Name of the new material.</param>
	/// <param name="shader">Shader that the new material will use.</param>
	/// <param name="anonymous">If false, material can be found by name.</param>
	/// <returns>The new material.</returns>
	public static Material Create( string materialName, Shader shader, bool anonymous = true )
	{
		ArgumentNullException.ThrowIfNull( shader );

		if ( !shader.IsAnonymous )
			return Create( materialName, shader.ResourcePath, anonymous );

		ThreadSafe.AssertIsMainThread();

		if ( BufferServices.IsDrawing() ) throw new System.Exception( "Material.Create cannot be called during rendering." );

		var material = MaterialServices.ManagedOnly() ? CreateManaged( shader.ResourcePath, materialName ) : MaterialServices.CreateNative( materialName, shader.ResourcePath, anonymous );
		if ( material is not null )
		{
			material.anonymousShader = shader;
			material.IsRuntime = true;
		}

		return material;
	}

	static Dictionary<string, Material> shaderMaterials = new Dictionary<string, Material>( StringComparer.OrdinalIgnoreCase );

	// Anonymous shaders have no path to key by, and their material shouldn't keep them alive
	static readonly ConditionalWeakTable<Shader, Material> anonymousShaderMaterials = new();

	/// <summary>
	/// Get an empty material based on the specified shader. This will cache the material so that subsequent calls
	/// will return the same material.
	/// </summary>
	public static Material FromShader( Shader shader )
	{
		if ( TextureServices.IsShuttingDown() || shader == null )
			return null;

		if ( shader.IsAnonymous )
			return anonymousShaderMaterials.GetValue( shader, x => Create( $"__shader_{x.ResourcePath.NormalizeFilename( false, true, '_' )}.vmat", x ) );

		var shaderPath = shader.ResourcePath.NormalizeFilename( false, true, '_' );
		if ( shaderMaterials.TryGetValue( shaderPath, out var material ) )
			return material;

		var materialName = $"__shader_{shaderPath}.vmat";

		material = Create( materialName, shader.ResourcePath );
		shaderMaterials[shaderPath] = material;
		return material;
	}

	/// <summary>
	/// Get an empty material based on the specified shader. This will cache the material so that subsequent calls
	/// will return the same material.
	/// </summary>
	public static Material FromShader( string path )
	{
		if ( TextureServices.IsShuttingDown() )
			return null;

		// An engine shader named by its path from before it moved into a folder by role: the one there now, one material for both
		path = Borealis.Shaders.ShaderAliases.ResolveMoved( path );

		var pathSpan = path.AsSpan();
		var shaderDirSpan = Path.GetDirectoryName( pathSpan );
		var shaderNameSpan = Path.GetFileNameWithoutExtension( pathSpan );
		var shaderPath = Path.Join( shaderDirSpan, shaderNameSpan ).NormalizeFilename( false, true, '_' );
		if ( shaderMaterials.TryGetValue( shaderPath, out var material ) )
			return material;

		var materialName = $"__shader_{shaderPath}.vmat";

		material = Create( materialName, path );
		shaderMaterials[shaderPath] = material;
		return material;
	}

	/// <summary>
	/// Dispose all cached shader materials created via <see cref="FromShader(Shader)"/> and <see cref="FromShader(string)"/>.
	/// Called during shutdown to release native strong handles before the resource system tears down.
	/// </summary>
	internal static void Shutdown()
	{
		foreach ( var material in shaderMaterials.Values )
		{
			material?.Destroy();
		}

		shaderMaterials.Clear();
	}

}
