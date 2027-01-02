using Borealis.Sdl;
using Borealis.Vulkan;
using Num = System.Numerics;

namespace Sandbox;

/// <summary>Draws a panel window on Borealis without creating a scene renderer.</summary>
internal sealed class DesktopWindowRenderer : IDesktopWindowRenderer
{
	readonly DrawingDevice device;
	readonly Borealis.Sdl.SdlWindow window;
	readonly SurfaceSource surface;
	readonly CocoaMetalLayer metalLayer;
	readonly bool isWayland;
	SwapChain swapChain;
	Texture target;
	bool vsyncWanted;
	bool presentModeWanted;
	bool disposed;
	long retryAt;
	string lastFailure;

	public Vector2 Size { get; private set; }
	public Texture Target => target;
	public bool VSync => swapChain is null || presentModeWanted ? vsyncWanted : swapChain.PresentMode == PresentMode.Fifo;

	internal DesktopWindowRenderer( DrawingDevice device, IntPtr handle, bool vsync )
	{
		this.device = device;
		vsyncWanted = vsync;
		window = Borealis.Sdl.SdlWindow.Wrap( handle );
		try
		{
			var native = window.NativeWindow;
			if ( native.Kind == SdlNativeWindow.Kinds.Cocoa )
			{
				metalLayer = CocoaMetalLayer.ForWindow( native.Window );
				metalLayer.Fit( window.PixelDensity );
				surface = SurfaceSource.Metal( metalLayer.Layer );
			}
			else
			{
				surface = native.Kind switch
				{
					SdlNativeWindow.Kinds.Win32 => SurfaceSource.Win32( native.Display, native.Window ),
					SdlNativeWindow.Kinds.X11 => SurfaceSource.Xlib( native.Display, native.Window ),
					SdlNativeWindow.Kinds.Wayland => SurfaceSource.Wayland( native.Display, native.Window ),
					_ => throw new PlatformNotSupportedException( $"Borealis can't present on {native.Kind} windows." ),
				};
			}

			isWayland = native.Kind == SdlNativeWindow.Kinds.Wayland;
			var (width, height) = window.PixelSize;
			Size = new Vector2( width, height );
			if ( !isWayland || window.Visible )
				TryPresenting( Math.Max( width, 1 ), Math.Max( height, 1 ) );
		}
		catch
		{
			swapChain?.Dispose();
			metalLayer?.Dispose();
			window.Dispose();
			throw;
		}
	}

	void TryPresenting( int width, int height )
	{
		try
		{
			swapChain = device.Gpu.CreateSwapChain( new SwapChainInfo
			{
				Surface = surface,
				Width = width,
				Height = height,
				PresentMode = vsyncWanted ? PresentMode.Fifo : PresentMode.Immediate,
				// UI shaders already encode their output and blend in gamma space.
				Linear = true,
			} );
			if ( lastFailure is not null ) Log.Info( "Borealis: the desktop window can be presented again." );
			lastFailure = null;
			presentModeWanted = false;
		}
		catch ( GpuException error ) when ( !error.IsDeviceLost )
		{
			PresentationUnavailable( error );
		}
	}

	void PresentationUnavailable( GpuException error )
	{
		var previous = swapChain;
		swapChain = null;
		previous?.Dispose();
		retryAt = Environment.TickCount64 + 2000;
		if ( lastFailure != error.Message )
			Log.Warning( $"Borealis: the desktop window will draw offscreen until presentation is available: {error.Message}" );
		lastFailure = error.Message;
	}

	public bool Update( Vector2 size )
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( size.x < 1 || size.y < 1 ) return false;

		var width = Math.Max( (int)size.x, 1 );
		var height = Math.Max( (int)size.y, 1 );
		size = new Vector2( width, height );
		metalLayer?.Fit( window.PixelDensity );

		if ( (!isWayland || window.Visible) && swapChain is null && Environment.TickCount64 >= retryAt ) TryPresenting( width, height );
		if ( swapChain is not null && !swapChain.Current.IsValid )
		{
			try
			{
				if ( presentModeWanted )
				{
					swapChain.SetPresentMode( vsyncWanted ? PresentMode.Fifo : PresentMode.Immediate );
					presentModeWanted = false;
				}
				if ( size != Size ) swapChain.Resize( width, height );
			}
			catch ( GpuException error ) when ( !error.IsDeviceLost )
			{
				PresentationUnavailable( error );
			}
		}

		if ( size == Size && target is not null ) return true;
		Size = size;
		ReleaseTarget();
		target = Texture.CreateRenderTarget().WithSize( width, height ).WithFormat( ImageFormat.RGBA8888 ).Create();
		return true;
	}

	public bool Present( Color background, bool clear, Action draw, Rect? only = null )
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( target is null ) return false;
		var chain = swapChain;
		if ( isWayland && !window.Visible )
		{
			chain = null;
		}
		else
		{
			var width = Math.Max( (int)Size.x, 1 );
			var height = Math.Max( (int)Size.y, 1 );
			if ( chain is null && Environment.TickCount64 >= retryAt )
			{
				TryPresenting( width, height );
				chain = swapChain;
			}
			if ( chain is not null )
			{
				try
				{
					if ( !chain.Current.IsValid )
					{
						if ( presentModeWanted )
						{
							chain.SetPresentMode( vsyncWanted ? PresentMode.Fifo : PresentMode.Immediate );
							presentModeWanted = false;
						}
						if ( width != chain.Width || height != chain.Height ) chain.Resize( width, height );
					}
					if ( !chain.Acquire( out _ ) ) return false;
				}
				catch ( GpuException error ) when ( !error.IsDeviceLost )
				{
					PresentationUnavailable( error );
					chain = null;
				}
			}
		}

		try
		{
			device.Begin();
			try
			{
				device.Target( target );
				if ( only is { } part ) device.Context.ClipTo( device.TextureOf( target ), new Num.Vector4( part.Left, part.Top, part.Width, part.Height ) );
				else if ( clear ) device.Context.Clear( new Num.Vector4( background.r, background.g, background.b, background.a ) );
				draw();
			}
			finally
			{
				try
				{
					device.Context.Unclip();
					if ( chain is not null ) device.Context.CopyToPresent( device.TextureOf( target ), chain.Current );
				}
				finally
				{
					device.End( chain );
				}
			}
		}
		finally
		{
			// An acquired image must be consumed even when panel drawing fails.
			if ( chain is { Current.IsValid: true } ) chain.Present();
		}
		return true;
	}

	public void SetVSync( bool enabled )
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( VSync == enabled ) return;
		vsyncWanted = enabled;
		presentModeWanted = true;
		if ( swapChain is null || swapChain.Current.IsValid ) return;
		try
		{
			swapChain.SetPresentMode( enabled ? PresentMode.Fifo : PresentMode.Immediate );
			presentModeWanted = false;
		}
		catch ( GpuException error ) when ( !error.IsDeviceLost )
		{
			PresentationUnavailable( error );
		}
	}

	public void ReleaseTarget()
	{
		target?.Dispose();
		target = null;
	}

	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		try
		{
			swapChain?.Dispose();
		}
		finally
		{
			swapChain = null;
			metalLayer?.Dispose();
			window.Dispose();
			ReleaseTarget();
		}
	}
}
