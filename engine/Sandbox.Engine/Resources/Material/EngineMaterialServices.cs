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
		MaterialServices.SetValueOnFile = static ( path, name, value ) => Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice gpu && gpu.SetValueOnLoadedMaterial( path, name, [value.x, value.y, value.z, value.w] );
		MaterialServices.SetIntOnFile = static ( path, name, value ) => Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice gpu && gpu.SetIntOnLoadedMaterial( path, name, value );
		MaterialServices.SetFeaturesOnFile = static ( path, features ) => Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice gpu && gpu.SetFeaturesOnLoadedMaterial( path, features );
		MaterialServices.ReplaceFile = ReplaceFile;
		MaterialServices.ClearReplacedFile = static path =>
		{
			if ( Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice gpu ) gpu.ClearMaterialReplacement( path );
		};
		MaterialServices.ReloadTextureFile = static path =>
		{
			if ( Borealis.RenderHost.Current?.Device is Borealis.Backend.BackendDevice gpu ) gpu.ReloadTexture( path.Replace( '\\', '/' ) );
		};
		MaterialServices.CreateNative = static ( name, shader, anonymous ) => EngineMaterialLoader.FromNative( MaterialSystem2.CreateRawMaterial( name, shader, anonymous ) );
		MaterialServices.CloneNative = static ( material, name ) => EngineMaterialLoader.FromNative( MaterialSystem2.CreateProceduralMaterialCopy( material.native, 0, true ), name );
		MaterialServices.Load = EngineMaterialLoader.Load;
		MaterialServices.LoadAsync = EngineMaterialLoader.LoadAsync;
	}

	static void ReplaceFile( string path, byte[] data )
	{
		if ( Borealis.RenderHost.Current?.Device is not Borealis.Backend.BackendDevice gpu ) return;

		Borealis.Source2.Materials.MaterialFile file = null;
		try
		{
			if ( data is not null ) file = Borealis.Source2.Materials.MaterialFile.ReadData( data );
		}
		catch ( System.IO.InvalidDataException )
		{
		}

		if ( file is null ) gpu.ClearMaterialReplacement( path );
		else gpu.ReplaceMaterial( path, file );
	}

	internal static void Preload()
	{
		using var timing = ProfileScope.Open( "Material.Preload" );
		Material.Preload();
	}
}
