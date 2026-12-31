using NativeEngine;
using System.IO;

namespace Sandbox;

/// <summary>
/// Utility methods for screen recording and screenshot functionality
/// </summary>
internal static class ScreenCaptureUtility
{
	static readonly HashSet<string> _takenFilenames = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Captures the current scene layer for screenshots and video recording.
	/// Call this after rendering any overlays that should appear in the capture.
	/// </summary>
	internal static void CaptureFrame()
	{
		// A Borealis.Vulkan window's frame: recorded from the bound target before the border is drawn; screenshots come from
		// the finished frame (BorealisVulkanWindow.EndFrame)
		if ( Graphics.Backend is BorealisVulkanRenderBackend gpu && ScreenRecorder.IsRecording() && BorealisVulkanWindow.Drawing?.StandardFrame() is { } frame )
			ScreenRecorder.RecordVideoFrame( gpu, frame );
	}

	internal static void DrawRecordingBorder()
	{
		if ( !ScreenRecorder.IsRecording() )
			return;

		var width = Graphics.Viewport.Width;
		var height = Graphics.Viewport.Height;

		const float rectSize = 4f;
		var color = new Color( 255, 0, 0, 10 );

		Graphics.DrawRoundedRectangle( new Rect( 0, 0, width, rectSize ), color );
		Graphics.DrawRoundedRectangle( new Rect( 0, height - rectSize, width, rectSize ), color );
		Graphics.DrawRoundedRectangle( new Rect( 0, rectSize, rectSize, height - (rectSize * 2) ), color );
		Graphics.DrawRoundedRectangle( new Rect( width - rectSize, rectSize, rectSize, height - (rectSize * 2) ), color );
	}

	/// <summary>
	/// Generates a timestamped screenshot filename, numbered when that name is on disk or already handed out this session
	/// </summary>
	public static string GenerateScreenshotFilename( string extension, string filePath = "screenshots" )
	{
		var fileName = SafePath.ToFileName( ScreenshotService.ScreenshotPrefix, "sbox_" );

		// Format extension with dot if needed
		string extensionSeparator = "";
		if ( !string.IsNullOrEmpty( extension ) && !extension.StartsWith( "." ) )
		{
			extensionSeparator = ".";
		}

		string timestamp = DateTime.Now.ToString( "yyyy.MM.dd.HH.mm.ss" );

		// Writers can open their file late (WebP on finish, the video command on its first frame), so names handed out count as taken
		lock ( _takenFilenames )
		{
			for ( int i = 1; ; i++ )
			{
				var suffix = i == 1 ? "" : $"-{i}";
				var name = $"{fileName}.{timestamp}{suffix}{extensionSeparator}{extension}";
				var screenshotFilename = string.IsNullOrEmpty( filePath ) ? name : Path.Combine( filePath, name );

				if ( !string.IsNullOrEmpty( filePath ) && !SafePath.IsWithin( filePath, screenshotFilename ) )
					throw new ArgumentException( $"Screenshot path escapes '{filePath}'", nameof( extension ) );

				if ( !File.Exists( screenshotFilename ) && _takenFilenames.Add( screenshotFilename ) )
					return screenshotFilename;
			}
		}
	}
}
