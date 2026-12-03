using NativeEngine;
using Sandbox.Mounting;

namespace Sandbox;

public partial class Material
{
	internal override void OnReloaded()
	{
		ShaderVersion++;
		_shaderName = null;
		_reloaded = true;
		Attributes.Set( native.GetRenderAttributes() );
		Reloaded?.Invoke( this );
	}

	/// <summary>
	/// Told of each material that reloaded (its file changed), after it has: a device drawing a copy of it takes the file again.
	/// </summary>
	internal static Action<Material> Reloaded;

	/// <summary>
	/// Moves on whenever the material's shader may have changed (a reload, <see cref="Shader"/> set), so what a device
	/// read of it (<c>"shader"</c>) is read again only then.
	/// </summary>
	internal int ShaderVersion { get; private set; }

	/// <summary>
	/// Load a material from disk. Has internal cache.
	/// </summary>
	/// <param name="filename">The filepath to load the material from.</param>
	/// <returns>The loaded material, or null</returns>
	public static Material Load( string filename ) => Load( (ResourceId)filename );

	internal static Material Load( ResourceId id )
	{
		if ( Application.IsShuttingDown )
			return null;

		ThreadSafe.AssertIsMainThread();

		if ( id.Guid is Guid guid )
		{
			if ( Game.Resources.TryGet<Material>( guid, out var resource ) )
				return resource;

			var native = NativeGlue.Resources.GetMaterial( id.Path, guid );
			return FromNative( native, name: native.IsError() ? id.Path : null );
		}

		var filename = id.Path;

		if ( filename.StartsWith( '/' ) || filename.StartsWith( '\\' ) )
			filename = filename[1..];

		if ( !string.IsNullOrWhiteSpace( filename ) && Directory.TryLoad( filename, out object model ) && model is Material m )
			return m;

		return FromNative( NativeGlue.Resources.GetMaterial( filename, Guid.Empty ), filename );
	}

	/// <summary>
	/// Load a material from disk. Has internal cache.
	/// </summary>
	/// <param name="filename">The filepath to load the material from.</param>
	/// <returns>The loaded material, or null</returns>
	public static async Task<Material> LoadAsync( string filename )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !string.IsNullOrWhiteSpace( filename ) && await Directory.TryLoadAsync( filename ) is Material m )
			return m;

		using var manifest = AsyncResourceLoader.Load( filename );
		if ( manifest is not null )
		{
			await manifest.WaitForLoad();
		}

		return FromNative( NativeGlue.Resources.GetMaterial( filename, Guid.Empty ) );
	}

	/// <summary>
	/// Try to make it so only one Material class exists for each material
	/// </summary>
	internal static Material FromNative( IMaterial native, string name = null )
	{
		if ( native.IsNull || !native.IsStrongHandleValid() )
			return null;

		var instanceId = native.GetBindingPtr().ToInt64();
		if ( NativeResourceCache.TryGetValue<Material>( instanceId, out var material ) )
		{
			// A destroyed wrapper at a reused address isn't this material: replace it, as Texture does
			if ( !material.IsValid )
			{
				NativeResourceCache.Remove( instanceId );
			}
			else
			{
				// The already loaded Material has it's own strong handle, we need to destroy the one just given to us to prevent leak.
				native.DestroyStrongHandle();
				return material;
			}
		}

		material = new Material( native, name ?? native.GetName() );
		NativeResourceCache.Add( instanceId, material );

		return material;
	}
}
