using NativeEngine;
using Sandbox.Engine.Settings;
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
	private static bool _renderingHighRes;

	/// <summary>
	/// Whether screen panels are being drawn for a screenshot.
	/// </summary>
	internal static bool IsCapturing => _renderingHighRes || !_pendingRequests.IsEmpty;

	/// <summary>
	/// Captures the screen and saves it as a PNG file.
	/// </summary>
	internal static string RequestCapture()
	{
		string filePath = ScreenCaptureUtility.GenerateScreenshotFilename( "png" );

		_pendingRequests.Enqueue( new ScreenshotRequest( filePath ) );

		return filePath;
	}

	/// <summary>Whether a screenshot was asked for and not taken yet.</summary>
	internal static bool HasPending => !_pendingRequests.IsEmpty;

	/// <summary>
	/// Take the screenshots asked for from a Borealis.Vulkan window's finished frame, read back once its last block has been
	/// submitted: <paramref name="frame"/> as the window presents it, RGBA8, or with <paramref name="hdrPaperWhite"/> the scRGB
	/// image an HDR window presents with SDR white at that many nits, saved as a gain-map JPEG beside the PNG
	/// (<see cref="GainMapJpeg"/>).
	/// </summary>
	internal static void ProcessFrame( BorealisVulkanRenderBackend backend, Texture frame, float hdrPaperWhite = 0 )
	{
		if ( _pendingRequests.IsEmpty ) return;

		byte[] pixels;
		try
		{
			pixels = hdrPaperWhite > 0 ? backend.ReadBytes( frame ) : System.Runtime.InteropServices.MemoryMarshal.AsBytes( backend.ReadPixels( frame ).AsSpan() ).ToArray();
		}
		catch ( Exception ex )
		{
			_pendingRequests.Clear();
			Log.Error( $"Error capturing screenshot: {ex.Message}" );
			return;
		}

		while ( _pendingRequests.TryDequeue( out var request ) )
		{
			if ( hdrPaperWhite > 0 ) SaveHdrInBackground( pixels, frame.Width, frame.Height, hdrPaperWhite, request.FilePath );
			else SaveInBackground( pixels, ImageFormat.RGBA8888, frame.Width, frame.Height, request.FilePath );
		}
	}

	/// <summary>Where the HDR screenshot beside <paramref name="filePath"/> goes: its name with <c>_hdr</c>, a JPEG.</summary>
	internal static string HdrPathOf( string filePath ) => Path.Combine( Path.GetDirectoryName( filePath ) ?? "", Path.GetFileNameWithoutExtension( filePath ) + "_hdr.jpg" );

	/// <summary>
	/// <see cref="SaveInBackground"/> for an HDR frame, scRGB half floats with SDR white at <paramref name="paperWhite"/> nits:
	/// the gain-map JPEG beside <paramref name="filePath"/> (<see cref="HdrPathOf"/>), and the PNG and Steam's copy from its SDR
	/// rendition, the highlights rolled off rather than clipped.
	/// </summary>
	internal static Task SaveHdrInBackground( byte[] rgbaHalf, int width, int height, float paperWhite, string filePath )
	{
		return Task.Run( () =>
		{
			byte[] sdr;
			try
			{
				(sdr, var jpeg) = GainMapJpeg.FromScRgb( rgbaHalf, width, height, paperWhite );
				var hdrPath = HdrPathOf( filePath );
				if ( Path.GetDirectoryName( hdrPath ) is { Length: > 0 } dir ) Directory.CreateDirectory( dir );
				File.WriteAllBytes( hdrPath, jpeg );
				Log.Info( $"HDR screenshot saved to: {hdrPath}" );
			}
			catch ( Exception ex )
			{
				Log.Error( $"Error saving HDR screenshot: {ex.Message}" );
				return;
			}

			if ( Save( sdr, ImageFormat.RGBA8888, width, height, filePath ) is { } rgbData )
				MainThread.Queue( () => Services.Screenshots.AddScreenshotToLibrary( rgbData, width, height ) );
		} );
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
		lock ( bitmap.Sync )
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

		if ( Rendering.SceneRenderer.Current == Rendering.SceneRenderer.None )
		{
			Log.Warning( "No renderer available for high-res screenshot." );
			return;
		}

		Bitmap captureBitmap = null;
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

			// Use the renderer's bitmap capture path, including its GPU resolve and readback.
			captureBitmap = new Bitmap( width, height );
			_renderingHighRes = true;
			camera.RenderToBitmap( captureBitmap );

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
			_renderingHighRes = false;
			camera.CustomSize = previousCustomSize;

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
