using NativeEngine;

namespace Sandbox;

internal sealed class NativeMaterialBacking( IMaterial native ) : IMaterialBacking
{
	internal IMaterial Native => native;
	public bool IsValid => native.IsValid;
	public Guid GetGuid() => native.GetGuid();
	public IRenderAttributeBacking GetRenderAttributes() => new NativeRenderAttributeBacking( native.GetRenderAttributes() );
	public Texture GetTexture( string name ) => EngineTextureLoader.FromMaterial( native, name );
	public Texture FirstTexture => EngineTextureLoader.FromMaterialFirst( native );
	public void Dispose()
	{
		NativeResourceCache.Remove( native.GetBindingPtr().ToInt64() );
		MainThread.Queue( () => native.DestroyStrongHandle() );
	}
	public string GetString( string name, string fallback ) => native.GetString( name, fallback );
	public bool HasParam( string name ) => native.HasParam( name );
	public Vector4 GetVector4( string name ) => native.GetVector4( name );
	public void Set( string name, string value ) => native.Set( name, value );
	public void Set( string name, Vector4 value ) => native.Set( name, value );
	public void SetEdited( bool value ) => native.SetEdited( value );
	public void ReloadStaticCombos(  ) => native.ReloadStaticCombos(  );
	public int GetIntAttributeOrDefault( string name, int fallback ) => native.GetIntAttributeOrDefault( name, fallback );
	public float GetFloatAttributeOrDefault( string name, float fallback ) => native.GetFloatAttributeOrDefault( name, fallback );
	public bool GetBoolAttributeOrDefault( string name, bool fallback ) => native.GetBoolAttributeOrDefault( name, fallback );
}

internal static class NativeMaterialExtensions
{
	extension( Material material )
	{
		internal IMaterial native => (material.Backing as NativeMaterialBacking)?.Native ?? default;
		internal Surface Surface
		{
			get
			{
				var native = material.native;
				if ( !native.IsValid ) return null;
				var index = native.GetPhysicsSurfaceProperties();
				return index < 0 ? null : Surface.FindByIndex( index );
			}
		}
	}
}
