using Borealis.Vulkan;

namespace Sandbox;

/// <summary>
/// What a game window's Vulkan surface is made from, captured on the main thread, where SDL's window queries and the Cocoa
/// layer have to be made. <see cref="BorealisVulkanWindow"/> takes over its wrappers; dispose it only if no window did.
/// </summary>
internal sealed class WindowSurface : IDisposable
{
	internal Borealis.Sdl.SdlWindow Sdl { get; private set; }
	internal SurfaceSource Surface { get; }
	internal CocoaMetalLayer MetalLayer { get; private set; }

	/// <summary>The window's size in pixels when it was captured.</summary>
	internal (int Width, int Height) PixelSize { get; }

	WindowSurface( Borealis.Sdl.SdlWindow sdl, SurfaceSource surface, CocoaMetalLayer metalLayer, (int, int) pixelSize )
	{
		Sdl = sdl;
		Surface = surface;
		MetalLayer = metalLayer;
		PixelSize = pixelSize;
	}

	/// <summary>Capture an SDL window's surface source and size. Main thread.</summary>
	internal static WindowSurface Of( IntPtr window )
	{
		// The engine's SDL window, wrapped by Borealis.Sdl (the same SDL3); the engine keeps owning it. Its surface is made from
		// the window system's handles rather than SDL's own surface call, which needs a window made for Vulkan
		var sdl = Borealis.Sdl.SdlWindow.Wrap( window );
		try
		{
			var native = sdl.NativeWindow;
			if ( native.Kind == Borealis.Sdl.SdlNativeWindow.Kinds.Cocoa )
			{
				var layer = CocoaMetalLayer.ForWindow( native.Window );
				layer.Fit( sdl.PixelDensity );
				return new WindowSurface( sdl, SurfaceSource.Metal( layer.Layer ), layer, sdl.PixelSize );
			}

			var surface = native.Kind switch
			{
				Borealis.Sdl.SdlNativeWindow.Kinds.Win32 => SurfaceSource.Win32( native.Display, native.Window ),
				Borealis.Sdl.SdlNativeWindow.Kinds.X11 => SurfaceSource.Xlib( native.Display, native.Window ),
				Borealis.Sdl.SdlNativeWindow.Kinds.Wayland => SurfaceSource.Wayland( native.Display, native.Window ),
				_ => throw new PlatformNotSupportedException( $"Borealis.Vulkan windows can't present on {native.Kind} windows" ),
			};
			return new WindowSurface( sdl, surface, null, sdl.PixelSize );
		}
		catch
		{
			sdl.Dispose();
			throw;
		}
	}

	/// <summary>Fit the macOS layer to the window after a resize. Main thread.</summary>
	internal void Fit() => MetalLayer?.Fit( Sdl?.PixelDensity );

	public void Dispose()
	{
		MetalLayer?.Dispose();
		MetalLayer = null;
		Sdl?.Dispose();
		Sdl = null;
	}
}

internal sealed partial class BorealisVulkanWindow
{
	/// <summary>
	/// Present a frame recorded straight into the next swap-chain image, outside the engine's frames and blocks: the startup
	/// splash's. <paramref name="record"/> gets the image in <see cref="ImageLayout.CopyDestination"/> and its size, and
	/// records transfers only; the image goes to <see cref="ImageLayout.Present"/> after. Its list is submitted with the swap
	/// chain and recycled on its own once the GPU is done with it, as <see cref="PresentAgain"/>'s are, so this never starts
	/// a device frame, never touches the backend's context or uploads, and is safe beside other threads recording and
	/// submitting. One thread at a time: whoever owns the window. False when nothing could be presented (minimised, no swap
	/// chain yet, or the GPU is too far behind).
	/// </summary>
	internal bool PresentDirect( Device gpu, int width, int height, Action<CommandList, TextureHandle, int, int> record )
	{
		if ( disposed || width < 1 || height < 1 ) return false;

		RecycleDirect( gpu );
		if ( direct.Count >= MaxDirectKept ) return false;

		if ( swapChain is null )
		{
			if ( Environment.TickCount64 < retryAt ) return false;
			TryPresenting( width, height );
			if ( swapChain is null ) return false;
		}

		if ( swapChain.Current.IsValid ) return false;

		// The layer is fitted on the main thread, which sees the resize (FitLayer)
		if ( swapChain.Width != width || swapChain.Height != height ) swapChain.Resize( width, height );
		Size = new Vector2( width, height );

		if ( !AcquireImage() ) return false;

		var image = swapChain.Current;
		var info = gpu.InfoOf( image );
		var list = gpu.BeginCommandList( QueueType.Graphics, "Startup splash" );
		SyncPoint submitted;
		try
		{
			list.Barrier( new TextureBarrier { Texture = image, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, MipCount = 1, LayerCount = 1 } );
			record( list, image, info.Width, info.Height );
			list.Barrier( new TextureBarrier { Texture = image, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.Present, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.None, MipCount = 1, LayerCount = 1 } );
			submitted = gpu.Submit( list, default, swapChain );
		}
		catch
		{
			list.Discard();

			// The acquired image has to be presented whatever happened, or nothing can acquire again: an empty one is cleared
			try { swapChain.Present(); } catch ( GpuException ) { }
			throw;
		}

		direct.Enqueue( (list, submitted) );
		LastDirect = submitted;
		swapChain.Present();
		return true;
	}

	/// <summary>Fit the macOS layer to the window after a resize. Main thread.</summary>
	internal void FitLayer() => metalLayer?.Fit( sdl?.PixelDensity );

	/// <summary>The last submission <see cref="PresentDirect"/> made, to wait for before handing the window on.</summary>
	internal SyncPoint LastDirect { get; private set; }

	// Lists PresentDirect submitted, oldest first, until the GPU is done with them
	readonly Queue<(CommandList List, SyncPoint Submitted)> direct = new();
	const int MaxDirectKept = 3;

	void RecycleDirect( Device gpu )
	{
		while ( direct.TryPeek( out var oldest ) && gpu.IsComplete( oldest.Submitted ) )
		{
			direct.Dequeue();

			// A device frame begun since recycles them itself
			gpu.TryRecycle( oldest.List, oldest.Submitted );
		}
	}

	/// <summary>
	/// Hand the window on from whoever was presenting with <see cref="PresentDirect"/>: wait for its submissions, so its
	/// lists and what they read are done with before the new owner's first device frame, and recycle them.
	/// </summary>
	internal void FinishDirect( Device gpu )
	{
		if ( LastDirect.IsValid && !gpu.IsLost ) gpu.Wait( LastDirect );
		RecycleDirect( gpu );
		direct.Clear();
	}
}
