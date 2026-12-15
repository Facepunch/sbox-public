using System.Runtime.CompilerServices;
using Sandbox.UI;
namespace Sandbox;

[SkipHotload]
internal static class EngineDesktopServices
{
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Usage", "CA2255", Justification = "Installs engine implementations before the independent service tiers are used by game or editor code." )]
	[ModuleInitializer]
	internal static void Initialize()
	{
		DesktopServices.CreateWindowRenderer = static ( window, vsync ) => RenderBackend.Default is BorealisVulkanRenderBackend backend ? new BorealisVulkanWindow( backend, window, vsync ) : null;
		DesktopServices.IsDrawing = static () => Graphics.IsActive || BorealisVulkanWindow.IsDrawing;
		DesktopServices.FrameEnd = static () => { BorealisVulkanRenderBackend.JoinRenderThread(); RenderTarget.EndOfFrame(); EngineLoop.DrainFrameEndDisposables(); };
		DesktopServices.DisposeAtFrameEnd = EngineLoop.DisposeAtFrameEnd;
		DesktopServices.Capture = Capture;
		StartupProfile.GpuMemory = static () => RenderBackend.Default is BorealisVulkanRenderBackend backend ? backend.Device.DescribeMemory() : null;
	}

	static Color32[] Capture( SurfaceWindow window, IBufferDevice selected )
	{
		var device = (RenderBackend)selected ?? RenderBackend.Default;
		var other = device != RenderBackend.Default;
		if ( other ) Record( window, device );
		try
		{
			var size = window.Surface.Size;
			using var target = Texture.CreateRenderTarget().WithSize( (int)size.x, (int)size.y ).WithFormat( ImageFormat.RGBA8888 ).Create( "Window capture" );
			BorealisVulkanWindow.Draw( device, target, window.BackgroundColor, window.ClearsBackground, window.Surface.Render );
			return device is BorealisVulkanRenderBackend borealis ? borealis.ReadPixels( target ) : target.GetPixels();
		}
		finally { if ( other ) Record( window, RenderBackend.Default ); }
	}

	static void Record( SurfaceWindow window, RenderBackend device )
	{
		var previous = Graphics.SetRecordingBackend( device );
		try { window.Surface.System.BuildCommandLists(); window.Surface.System.CombineCommandLists(); }
		finally { Graphics.SetRecordingBackend( previous ); }
	}
}
