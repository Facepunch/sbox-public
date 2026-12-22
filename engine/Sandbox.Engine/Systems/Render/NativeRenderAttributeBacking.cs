using NativeEngine;
using Sandbox.Rendering;

namespace Sandbox;

internal sealed class NativeRenderAttributeBacking( CRenderAttributes native ) : IRenderAttributeBacking
{
	internal CRenderAttributes Native => native;
	public bool IsValid => native.IsValid;
	public void Dispose() => native.DeleteThis();
	public void Clear( bool freeMemory, bool freeObjects ) => native.Clear( freeMemory, freeObjects );
	public bool IsEmpty() => native.IsEmpty();
	public void SetComboValue( StringToken name, byte value ) => native.SetComboValue( name, value );
	public byte GetComboValue( StringToken name, byte fallback ) => native.GetComboValue( name, fallback );
	public void SetPtrValue( StringToken name, IntPtr value ) => native.SetPtrValue( name, value );
	public void SetIntVector4DValue( StringToken name, int x, int y, int z, int w ) => native.SetIntVector4DValue( name, x, y, z, w );
	public void ClearTextureValue( StringToken name ) => native.ClearTextureValue( name );
	public void SetIntValue( StringToken name, int value ) => native.SetIntValue( name, value );
	public int GetIntValue( StringToken name, int fallback ) => native.GetIntValue( name, fallback );
	public void SetFloatValue( StringToken name, float value ) => native.SetFloatValue( name, value );
	public float GetFloatValue( StringToken name, float fallback ) => native.GetFloatValue( name, fallback );
	public void SetBoolValue( StringToken name, bool value ) => native.SetBoolValue( name, value );
	public bool GetBoolValue( StringToken name, bool fallback ) => native.GetBoolValue( name, fallback );
	public void SetVectorValue( StringToken name, Vector3 value ) => native.SetVectorValue( name, value );
	public Vector3 GetVectorValue( StringToken name, Vector3 fallback ) => native.GetVectorValue( name, fallback );
	public void SetVector4DValue( StringToken name, Vector4 value ) => native.SetVector4DValue( name, value );
	public Vector4 GetVector4DValue( StringToken name, Vector4 fallback ) => native.GetVector4DValue( name, fallback );
	public void SetVMatrixValue( StringToken name, Matrix value ) => native.SetVMatrixValue( name, value );
	public Matrix GetVMatrixValue( StringToken name, Matrix fallback ) => native.GetVMatrixValue( name, fallback );
	public void SetVector2DValue( StringToken name, Vector2 value ) => native.SetVector2DValue( name, value );
	public void SetStringValue( StringToken name, string value ) => native.SetStringValue( name, value );
	public void DeleteFloatValue( StringToken name ) => native.DeleteFloatValue( name );
	public void DeleteVector2DValue( StringToken name ) => native.DeleteVector2DValue( name );
	public void DeleteVector4DValue( StringToken name ) => native.DeleteVector4DValue( name );
	public void SetSamplerValue( StringToken name, SamplerState value ) => native.SetSamplerValue( name, new( value ) );
	public Texture GetTexture( StringToken name ) => EngineTextureLoader.FromAttributes( native, name );
	public void MergeToPtr( IRenderAttributeBacking destination ) => native.MergeToPtr( ((NativeRenderAttributeBacking)destination).Native );

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "This wrapper borrows native attributes owned by the engine; disposing it would delete the borrowed allocation." )]
	internal static RenderAttributes Wrap( CRenderAttributes native ) => new( new NativeRenderAttributeBacking( native ) );
}

internal static class NativeRenderAttributeExtensions
{
	internal static CRenderAttributes Get( this RenderAttributes attributes ) => (attributes.Backing as NativeRenderAttributeBacking)?.Native ?? default;
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "This wrapper borrows native attributes owned by the engine; disposing it would delete the borrowed allocation." )]
	internal static void Set( this RenderAttributes attributes, CRenderAttributes native ) => attributes.SetBacking( new NativeRenderAttributeBacking( native ) );
}
