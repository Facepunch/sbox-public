using NativeEngine;

namespace Sandbox;

internal static partial class EngineMaterialServices
{
	internal static void Initialize()
	{
		MaterialServices.ReadShaderName = static data => Borealis.Source2.Materials.MaterialFile.Read( data ).Shader;
		MaterialServices.ManagedOnly = static () => Application.IsManagedOnly;
		MaterialServices.LegacyTextureNames = static () => Application.GamePackage?.ApiVersion < 22;
		MaterialServices.DisposeAtFrameEnd = EngineLoop.DisposeAtFrameEnd;
		if ( Application.IsStandalonePanelBuild ) return;
		MaterialServices.CreateNative = static ( name, shader, anonymous ) => EngineMaterialLoader.FromNative( MaterialSystem2.CreateRawMaterial( name, shader, anonymous ) );
		MaterialServices.CloneNative = static ( material, name ) => EngineMaterialLoader.FromNative( MaterialSystem2.CreateProceduralMaterialCopy( material.native, 0, true ), name );
		MaterialServices.Load = EngineMaterialLoader.Load;
		MaterialServices.LoadAsync = EngineMaterialLoader.LoadAsync;
	}

	internal static void Preload()
	{
		using var timing = ProfileScope.Open( "Material.Preload" );
		Material.Preload();
	}
}
