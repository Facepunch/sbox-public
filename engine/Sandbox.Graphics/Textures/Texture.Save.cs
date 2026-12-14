namespace Sandbox;

public partial class Texture
{
	/// <summary>Creates a VTEX file from this texture, optionally overriding its format.</summary>
	public byte[] SaveToVtex( ImageFormat? formatOverride = null ) => TextureServices.SaveVtex( this, formatOverride, false ).GetAwaiter().GetResult();
	/// <summary>Reads this texture on the calling thread and encodes its VTEX file asynchronously.</summary>
	public Task<byte[]> SaveToVtexAsync( ImageFormat? format = null ) => TextureServices.SaveVtex( this, format, true );
}
