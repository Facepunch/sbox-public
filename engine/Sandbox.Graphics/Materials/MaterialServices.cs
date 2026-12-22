namespace Sandbox;

/// <summary>Optional backing for a material owned by an engine resource loader.</summary>
internal interface IMaterialBacking : IDisposable
{
	bool IsValid { get; }
	Guid GetGuid();
	IRenderAttributeBacking GetRenderAttributes();
	Texture GetTexture( string name );
	Texture FirstTexture { get; }
	string GetString( string name, string fallback );
	bool HasParam( string name );
	Vector4 GetVector4( string name );
	void Set( string name, string value );
	void Set( string name, Vector4 value );
	void SetEdited( bool value );
	void ReloadStaticCombos();
	int GetIntAttributeOrDefault( string name, int fallback );
	float GetFloatAttributeOrDefault( string name, float fallback );
	bool GetBoolAttributeOrDefault( string name, bool fallback );
}

internal static class MaterialServices
{
	internal static Func<byte[], string> ReadShaderName = _ => null;
	internal static Func<bool> ManagedOnly = () => true;
	internal static Func<bool> LegacyTextureNames = () => false;
	internal static Func<string, string, bool, Material> CreateNative = ( _, _, _ ) => throw HostRequired();
	internal static Func<Material, string, Material> CloneNative = ( _, _ ) => throw HostRequired();
	internal static Func<ResourceId, Material> Load = _ => throw HostRequired();
	internal static Func<string, Task<Material>> LoadAsync = _ => throw HostRequired();
	internal static Action<IDisposable> DisposeAtFrameEnd = value => value.Dispose();

	// Scene material editing is supplied by the engine. A drawing-only host owns no loaded scene materials.
	internal static Func<string, string, Vector4, bool> SetValueOnFile = ( _, _, _ ) => false;
	internal static Func<string, string, int, bool> SetIntOnFile = ( _, _, _ ) => false;
	internal static Func<string, IReadOnlyDictionary<string, int>, bool> SetFeaturesOnFile = ( _, _ ) => false;
	internal static Action<string, byte[]> ReplaceFile = ( _, _ ) => { };
	internal static Action<string> ClearReplacedFile = _ => { };
	internal static Action<string> ReloadTextureFile = _ => { };

	static InvalidOperationException HostRequired() => new( "Loading an engine material requires a configured material host." );
}
