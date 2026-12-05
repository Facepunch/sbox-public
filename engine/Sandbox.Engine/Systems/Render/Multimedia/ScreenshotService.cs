using NativeEngine;
using Sandbox.Engine.Settings;
using Sandbox.Rendering;
using Sandbox.UI;
using System.Collections.Concurrent;
using System.IO;

namespace Sandbox;

/// <summary>
/// Provides functionality to capture and save screenshots in various formats.
/// </summary>
internal static class ScreenshotService
{
	[ConVar( "screenshot_prefix", ConVarFlags.Protected, Help = "Prefix for auto-generated screenshot filenames" )]
	public static string ScreenshotPrefix { get; set; } = "sbox";

	private record ScreenshotRequest( string FilePath );

	private static readonly ConcurrentQueue<ScreenshotRequest> _pendingRequests = new();

	/// <summary>
	/// Captures the screen and saves it as a PNG file.
	/// </summary>
	internal static string RequestCapture()
	{
		string filePath = ScreenCaptureUtility.GenerateScreenshotFilename( "png" );

		_pendingRequests.Enqueue( new ScreenshotRequest( filePath ) );

		return filePath;
	}

	/// <summary>
	/// Take the screenshots asked for from a Borealis.Vulkan window's finished frame, <paramref name="frame"/> (RGBA8, as the window
	/// presents it), read back once its last block has been submitted.
	/// </summary>
	internal static void ProcessFrame( BorealisVulkanRenderBackend backend, Texture frame )
	{
		if ( _pendingRequests.IsEmpty ) return;

		byte[] pixels;
		try
		{
			pixels = System.Runtime.InteropServices.MemoryMarshal.AsBytes( backend.ReadPixels( frame ).AsSpan() ).ToArray();
		}
		catch ( Exception ex )
		{
			_pendingRequests.Clear();
			Log.Error( $"Error capturing screenshot: {ex.Message}" );
			return;
		}

		while ( _pendingRequests.TryDequeue( out var request ) )
		{
			SaveInBackground( pixels, ImageFormat.RGBA8888, frame.Width, frame.Height, request.FilePath );
		}
	}

	/// <summary>
	/// Convert, encode and write a screenshot on a worker: that takes hundreds of milliseconds at 1080p, which the frame it
	/// was taken in (drawn on the render thread) would otherwise wait for. Steam's library gets it on the main thread.
	/// </summary>
	internal static Task SaveInBackground( byte[] pixels, ImageFormat format, int width, int height, string filePath )
	{
		return Task.Run( () =>
		{
			if ( Save( pixels, format, width, height, filePath ) is { } rgbData )
				MainThread.Queue( () => Services.Screenshots.AddScreenshotToLibrary( rgbData, width, height ) );
		} );
	}

	/// <summary>The managed thread the last screenshot was saved on, for tests.</summary>
	internal static int SavedOnThread { get; private set; }

	// The RGB pixels for Steam's library, or null when it couldn't be saved
	static byte[] Save( ReadOnlySpan<byte> data, ImageFormat format, int width, int height, string filePath )
	{
		SavedOnThread = Environment.CurrentManagedThreadId;
		try
		{
			using var bitmap = new Bitmap( width, height );

			if ( !CopyReadbackToBitmap( data, format, width, height, bitmap ) )
			{
				Log.Warning( $"Can't save screenshot, unsupported render target format {format}" );
				return null;
			}

			var rgbData = bitmap.ToFormat( ImageFormat.RGB888 );

			var dir = Path.GetDirectoryName( filePath );
			if ( dir != null )
			{
				Directory.CreateDirectory( dir );
			}
			var encodedBytes = bitmap.ToPng();
			File.WriteAllBytes( filePath, encodedBytes );
			Log.Info( $"Screenshot saved to: {filePath}" );
			return rgbData;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Error creating bitmap from texture: {ex.Message}" );
			return null;
		}
	}

	/// <summary>
	/// Copies texture readback data into an RGBA8888 bitmap, converting from the source format if needed.
	/// The swapchain isn't always RGBA8888, e.g. Linux surfaces are usually BGRA8888.
	/// </summary>
	internal static unsafe bool CopyReadbackToBitmap( ReadOnlySpan<byte> data, ImageFormat format, int width, int height, Bitmap bitmap )
	{
		var buffer = bitmap.GetBuffer();

		if ( format is ImageFormat.RGBA8888 or ImageFormat.RGBA8888_LINEAR )
		{
			data.CopyTo( buffer );
			return true;
		}

		fixed ( byte* src = data )
		fixed ( byte* dst = buffer )
		{
			return ImageLoader.ConvertImageFormat( (IntPtr)src, format, (IntPtr)dst, ImageFormat.RGBA8888, width, height, 0, width * 4 );
		}
	}

	public static void TakeHighResScreenshot( Scene scene, int width, int height )
	{
		if ( !scene.IsValid() )
		{
			Log.Warning( "No valid scene available for high-res screenshot." );
			return;
		}

		const int MaxDimension = 16384;

		var requestedSize = new Vector2( width, height );

		if ( width <= 0 || height <= 0 )
		{
			Log.Warning( "screenshot_highres requires width and height greater than zero." );
			return;
		}

		if ( width > MaxDimension || height > MaxDimension )
		{
			Log.Warning( $"screenshot_highres maximum dimension is {MaxDimension}px." );
			return;
		}

		if ( scene.Camera is not { } camera || !camera.IsValid() )
		{
			Log.Warning( "Active scene does not have a main camera to capture from." );
			return;
		}

		Bitmap captureBitmap = null;
		RenderTarget renderTarget = null;
		var previousCustomSize = camera.CustomSize;
		var previousScreenSize = Screen.Size;
		var screenSizeChanged = previousScreenSize != requestedSize;

		try
		{
			if ( screenSizeChanged )
			{
				Screen.Size = requestedSize;
			}

			camera.CustomSize = requestedSize;

			ResizeUI( camera, requestedSize );

			renderTarget = RenderTarget.GetEngineTemporary( width, height, ImageFormat.RGBA8888, ImageFormat.None, MultisampleAmount.MultisampleNone, 1, "HighResScreenshot" );
			if ( renderTarget is null )
			{
				Log.Warning( "Failed to create render target for high-res screenshot." );
				return;
			}

			var viewSetup = new ViewSetup
			{
				Samples = Graphics.RenderMultiSampleToNum( Graphics.BestMultisampleType( RenderSettings.Instance.AntiAliasQuality.ToEngine() ) )
			};

			if ( !camera.RenderToTexture( renderTarget.ColorTarget, viewSetup ) )
			{
				Log.Warning( "Camera failed to render to texture for high-res screenshot." );
				return;
			}

			captureBitmap = renderTarget.ColorTarget.GetBitmap( 0 );
			if ( captureBitmap is null || !captureBitmap.IsValid )
			{
				Log.Warning( "Failed to read pixels from render target for high-res screenshot." );
				return;
			}

			var filePath = ScreenCaptureUtility.GenerateScreenshotFilename( "png" );
			var directory = Path.GetDirectoryName( filePath );
			if ( !string.IsNullOrEmpty( directory ) )
			{
				Directory.CreateDirectory( directory );
			}

			var pngData = captureBitmap.ToPng();

			File.WriteAllBytes( filePath, pngData );

			Log.Info( $"High-res screenshot saved to: {filePath} ({width}x{height})" );
		}
		catch ( Exception ex )
		{
			Log.Error( $"Failed to capture high-res screenshot: {ex.Message}" );
		}
		finally
		{
			camera.CustomSize = previousCustomSize;

			renderTarget?.Dispose();

			captureBitmap?.Dispose();

			if ( screenSizeChanged )
			{
				Screen.Size = previousScreenSize;
				ResizeUI( camera, previousScreenSize );
			}

			if ( camera.IsValid() )
			{
				camera.InitializeRendering();
			}
		}
	}

	private static void ResizeUI( CameraComponent camera, Vector2 size )
	{
		if ( !camera.IsValid() )
			return;

		if ( !camera.Scene.IsValid() )
			return;

		foreach ( var panel in camera.Scene.GetAll<ScreenPanel>() )
		{
			if ( !panel.IsValid() || !panel.Active )
				continue;

			var target = panel.TargetCamera ?? (camera.IsMainCamera ? camera : null);
			if ( target != camera )
				continue;

			if ( camera.RenderExcludeTags.HasAny( panel.GameObject.Tags ) )
				continue;

			if ( panel.GetPanel() is not RootPanel rootPanel )
				continue;

			if ( !rootPanel.IsValid() )
				continue;

			if ( rootPanel.PanelBounds.Width == size.x && rootPanel.PanelBounds.Height == size.y )
				continue;

			var screenRect = new Rect( 0, 0, size.x, size.y );

			rootPanel.PreLayout( screenRect );
			rootPanel.CalculateLayout();
			rootPanel.PostLayout();
			rootPanel.BuildCommandList();
		}
	}
}
