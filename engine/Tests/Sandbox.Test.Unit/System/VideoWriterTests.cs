using System;

namespace SystemTests;

/// <summary>
/// Checks video writer settings without loading native encoders.
/// </summary>
[TestClass]
public class VideoWriterTests
{
	/// <summary>
	/// Invalid settings fail before any native allocation.
	/// </summary>
	[TestMethod]
	[DataRow( 0, 64, 30, 8 )]
	[DataRow( int.MaxValue, 64, 30, 8 )]
	[DataRow( 64, -1, 30, 8 )]
	[DataRow( 64, 4321, 30, 8 )]
	[DataRow( 64, 64, -1, 8 )]
	[DataRow( 64, 64, 241, 8 )]
	[DataRow( 64, 64, 30, -1 )]
	[DataRow( 64, 64, 30, 101 )]
	public void RejectInvalidBounds( int width, int height, int fps, int bitrate )
	{
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => VideoWriter.ValidateConfig( new()
		{
			Width = width,
			Height = height,
			FrameRate = fps,
			Bitrate = bitrate,
			Codec = VideoWriter.Codec.VP9,
			Container = VideoWriter.Container.MP4
		} ) );
	}

	/// <summary>
	/// Unknown enums cannot become native options or filename extensions.
	/// </summary>
	[TestMethod]
	public void RejectInvalidEnums()
	{
		var config = new VideoWriter.Config { Width = 64, Height = 64, Codec = VideoWriter.Codec.VP9 };
		VideoWriter.ValidateConfig( config );
		config.Container = (VideoWriter.Container)999;
		Assert.ThrowsException<ArgumentException>( () => VideoWriter.ValidateConfig( config ) );
		config.Container = VideoWriter.Container.MP4;
		config.Preset = (VideoWriter.EncodingPreset)999;
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => VideoWriter.ValidateConfig( config ) );
		config.Preset = VideoWriter.EncodingPreset.Fast;
		config.AudioCodec = (VideoWriter.AudioCodec)999;
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => VideoWriter.ValidateConfig( config ) );
		config.AudioCodec = VideoWriter.AudioCodec.Opus;
		config.Codec = (VideoWriter.Codec)999;
		Assert.ThrowsException<ArgumentException>( () => VideoWriter.ValidateConfig( config ) );
	}

	/// <summary>
	/// H.264 and AAC only go in MP4.
	/// </summary>
	[TestMethod]
	public void RejectCodecsTheContainerCannotHold()
	{
		var config = new VideoWriter.Config { Width = 64, Height = 64, Codec = VideoWriter.Codec.H264, AudioCodec = VideoWriter.AudioCodec.AAC };
		VideoWriter.ValidateConfig( config );

		config.Container = VideoWriter.Container.WebM;
		Assert.ThrowsException<ArgumentException>( () => VideoWriter.ValidateConfig( config ) );

		config.Codec = VideoWriter.Codec.AV1;
		Assert.ThrowsException<ArgumentException>( () => VideoWriter.ValidateConfig( config ) );

		config.AudioCodec = VideoWriter.AudioCodec.Opus;
		VideoWriter.ValidateConfig( config );
	}

	/// <summary>
	/// Movie Maker exports MP4 as H.264 and AAC, and WebM, which can't hold them, as AV1 and Opus.
	/// </summary>
	[TestMethod]
	public void MovieExportUsesCodecsTheContainerCanHold()
	{
		var export = new Sandbox.MovieMaker.VideoExportConfig();

		var webm = export.GetVideoWriterConfig( "movie.webm" );
		VideoWriter.ValidateConfig( webm );
		Assert.AreEqual( VideoWriter.Codec.AV1, webm.Codec );
		Assert.AreEqual( VideoWriter.AudioCodec.Opus, webm.AudioCodec );

		var mp4 = export.GetVideoWriterConfig( "movie.mp4" );
		Assert.AreEqual( VideoWriter.Codec.H264, mp4.Codec );
		Assert.AreEqual( VideoWriter.AudioCodec.AAC, mp4.AudioCodec );
	}

	/// <summary>
	/// Movie Maker's recommended bitrate stays within what the writer accepts.
	/// </summary>
	[TestMethod]
	[DataRow( 3840, 2160, 120 )]
	[DataRow( 2560, 1440, 144 )]
	[DataRow( 7680, 4320, 120 )]
	public void MovieExportBitrateFitsWriter( int width, int height, int fps )
	{
		var export = new Sandbox.MovieMaker.VideoExportConfig { Resolution = new( width, height ), FrameRate = fps };
		var config = export.GetVideoWriterConfig( "movie.mp4" );
		VideoWriter.ValidateConfig( config );
		Assert.AreEqual( VideoWriter.MaxBitrate, config.Bitrate );
	}

	/// <summary>
	/// Captures started in the same second never share a file.
	/// </summary>
	[TestMethod]
	public void FilenamesAreUnique()
	{
		var first = ScreenCaptureUtility.GenerateScreenshotFilename( "mp4" );
		var second = ScreenCaptureUtility.GenerateScreenshotFilename( "mp4" );
		Assert.AreNotEqual( first, second );
	}
}
