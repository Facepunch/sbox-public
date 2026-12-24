namespace Sandbox;

public sealed partial class Material
{
	internal override void OnReloaded()
	{
		ShaderVersion++;
		_shaderName = null;
		_reloaded = true;
		Attributes.SetBacking( Backing?.GetRenderAttributes() );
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

	/// <summary>Load a material from disk through the configured resource host.</summary>
	public static Material Load( string filename ) => Load( (ResourceId)filename );
	internal static Material Load( ResourceId id ) => MaterialServices.Load( id );
	/// <summary>Load a material asynchronously through the configured resource host.</summary>
	public static Task<Material> LoadAsync( string filename ) => MaterialServices.LoadAsync( filename );
}
