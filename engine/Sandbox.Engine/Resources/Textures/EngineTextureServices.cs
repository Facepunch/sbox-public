using Sandbox.Engine;

namespace Sandbox;

internal static partial class EngineTextureServices
{
	internal static void Initialize()
	{
		ComputeServices.Dispatch = static ( material, attributes, x, y, z ) => Graphics.Backend.Dispatch( material, attributes, x, y, z );
		ComputeServices.DispatchIndirect = static ( material, attributes, buffer, offset ) => Graphics.Backend.DispatchIndirect( material, attributes, buffer, offset );
		RenderAttributeServices.CountSplit = Rendering.RenderSync.CountAttributeSplit;
		RenderAttributeServices.Create = static () => Application.IsManagedOnly ? null : new NativeRenderAttributeBacking( NativeEngine.CRenderAttributes.Create() );
		BufferServices.CurrentDevice = static () => Graphics.Backend;
		BufferServices.DefaultDevice = static () => RenderBackend.Default;
		BufferServices.IsDrawing = static () => Graphics.IsActive;
		BufferServices.Epoch = static () => Rendering.RenderSync.Epoch;
		BufferServices.Overlapping = static () => Rendering.RenderSync.Overlapping;
		BufferServices.OnRenderThread = static () => Rendering.RenderSync.OnRenderThread;
		BufferServices.ReleaseEverywhere = RenderBackend.ReleaseEverywhere;
		BufferServices.SamplerIndex = static sampler => Graphics.Backend.SamplerIndex( sampler );
		TextureServices.FrameCount = static () => Application.FrameCount;
		TextureServices.IsShuttingDown = static () => Application.IsShuttingDown;
		TextureServices.ScreenMultisample = static () => Graphics.IdealMsaaLevel.ToEngine();
		TextureServices.TextureIndex = static texture => Graphics.Backend.TextureIndex( texture );
		TextureServices.Release = static texture => RenderBackend.Default.Release( texture );
		TextureServices.ForgetFile = static path => RenderBackend.Default.ForgetFile( path );
		TextureServices.ReleaseEverywhere = RenderBackend.ReleaseEverywhere;
		TextureServices.InitializeStream = TextureStreamSource.Initialize;
		TextureServices.ForgetStream = TextureStreamSource.Forget;
		TextureServices.CopyStream = TextureStreamSource.Copy;
		TextureServices.DetachStream = TextureStreamSource.Detach;
		TextureServices.AdoptEverywhere = RenderBackend.AdoptEverywhere;
		TextureServices.ClearEverywhere = RenderBackend.ClearEverywhere;
		TextureServices.UpdateEverywhere = RenderBackend.UpdateEverywhere;
		TextureServices.SheetData = static texture => RenderBackend.Default.SheetData( texture );
		TextureServices.MarkUsed = static ( texture, size ) => RenderBackend.Default.MarkUsed( texture, size );
		TextureServices.ReadDescription = ReadDescription;
		TextureServices.ReadPixels = static ( texture, source, slice, mip, destination, data, format, stride ) => RenderBackend.Default.ReadPixels( texture, source, slice, mip, destination, data, format, stride );
		TextureServices.ReadPixels3D = static ( texture, source, mip, destination, data, format ) => RenderBackend.Default.ReadPixels3D( texture, source, mip, destination, data, format );
		TextureServices.ReadTextureAsync = AsyncGPUReadback.ReadTextureAsync;
		TextureServices.FileSystem = static () => GlobalContext.Current.FileMount;
		TextureServices.CancellationToken = static () => GlobalContext.Current.CancellationTokenSource?.Token ?? default;
		TextureServices.Load = EngineTextureLoader.LoadInternal;
		TextureServices.TryLoad = EngineTextureLoader.TryToLoad;
		TextureServices.LoadResource = EngineTextureLoader.Load;
		TextureServices.Find = EngineTextureLoader.Find;
		TextureServices.Hotload = EngineTextureLoader.Hotload;

		if ( Application.IsStandalonePanelBuild ) return;
		TextureServices.LoadCompiled = EngineTextureLoader.LoadCompiled;
		TextureServices.ConvertImageFormat = NativeEngine.ImageLoader.ConvertImageFormat;
		TextureServices.SaveVtex = EngineTextureWriter.SaveToVtex;
	}
}
