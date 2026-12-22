using System;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// Exercises native output and writer lifetime.
/// </summary>
[TestClass]
public class VideoWriterTest
{
	static VideoWriter.Config Settings => new()
	{
		Width = 64,
		Height = 64,
		FrameRate = 30,
		Bitrate = 1,
		Codec = VideoWriter.Codec.VP9,
		Container = VideoWriter.Container.MP4
	};

	/// <summary>
	/// A created writer encodes into the screenshots folder, finishes once, and rejects frames afterwards.
	/// </summary>
	[TestMethod]
	public async Task EncodeAndFinish()
	{
		using var writer = VideoWriter.Create( Settings );
		try
		{
			Assert.AreEqual( "screenshots", Path.GetFileName( Path.GetDirectoryName( writer.Filename ) ) );
			Assert.AreEqual( ".mp4", Path.GetExtension( writer.Filename ) );
			Assert.ThrowsException<ArgumentException>( () => writer.AddFrame( new byte[1] ) );
			Assert.IsTrue( writer.AddFrame( new byte[64 * 64 * 4], TimeSpan.Zero ) );

			var finish = writer.FinishAsync();
			Assert.AreSame( finish, writer.FinishAsync() );
			Assert.IsFalse( writer.AddFrame( new byte[64 * 64 * 4] ) );
			Assert.IsFalse( writer.ReadyForVideoFrame );
			await finish;

			Assert.IsTrue( new FileInfo( writer.Filename ).Length > 0 );
		}
		finally
		{
			writer.Dispose();
			File.Delete( writer.Filename );
		}
	}

	/// <summary>
	/// The editor's public writer factory, given no path, throws before creating a native encoder.
	/// Otherwise the null is marshalled as a null pointer, and native Initialize reads it while copying the filename.
	/// </summary>
	[TestMethod]
	public void CreateVideoWriterRejectsNullPathBeforeNative()
	{
		var ex = Assert.ThrowsException<ArgumentNullException>( () => Editor.EditorUtility.CreateVideoWriter( null, Settings ) );
		Assert.AreEqual( "path", ex.ParamName );
	}

	/// <summary>
	/// Failed native initialization throws instead of returning a broken writer.
	/// </summary>
	[TestMethod]
	public void FailedOutput()
	{
		var directory = Path.Combine( Path.GetTempPath(), $"missing-video-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( directory );
		try
		{
			Assert.ThrowsException<InvalidOperationException>( () => new VideoWriter( directory, Settings ) );
		}
		finally
		{
			Directory.Delete( directory );
		}
	}
}
