using Sandbox.Rendering;

namespace Sandbox;

internal interface IRenderAttributeBacking : IDisposable
{
	bool IsValid { get; }
	void Clear( bool freeMemory, bool freeObjects );
	bool IsEmpty(  );
	void SetComboValue( StringToken name, byte value );
	byte GetComboValue( StringToken name, byte fallback );
	void SetPtrValue( StringToken name, IntPtr value );
	void SetIntVector4DValue( StringToken name, int x, int y, int z, int w );
	void ClearTextureValue( StringToken name );
	void SetIntValue( StringToken name, int value );
	int GetIntValue( StringToken name, int fallback );
	void SetFloatValue( StringToken name, float value );
	float GetFloatValue( StringToken name, float fallback );
	void SetBoolValue( StringToken name, bool value );
	bool GetBoolValue( StringToken name, bool fallback );
	void SetVectorValue( StringToken name, Vector3 value );
	Vector3 GetVectorValue( StringToken name, Vector3 fallback );
	void SetVector4DValue( StringToken name, Vector4 value );
	Vector4 GetVector4DValue( StringToken name, Vector4 fallback );
	void SetVMatrixValue( StringToken name, Matrix value );
	Matrix GetVMatrixValue( StringToken name, Matrix fallback );
	void SetVector2DValue( StringToken name, Vector2 value );
	void SetStringValue( StringToken name, string value );
	void DeleteFloatValue( StringToken name );
	void DeleteVector2DValue( StringToken name );
	void DeleteVector4DValue( StringToken name );
	void SetSamplerValue( StringToken name, SamplerState value );
	Texture GetTexture( StringToken name );
	void MergeToPtr( IRenderAttributeBacking destination );
}

internal static class RenderAttributeServices
{
	internal static Func<IRenderAttributeBacking> Create = () => null;
	internal static Action CountSplit = () => { };
}
