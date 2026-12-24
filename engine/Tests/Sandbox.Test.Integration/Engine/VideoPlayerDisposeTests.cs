using System;

namespace EngineTests;

// A frame callback runs inside the native player's Update, which keeps using the player after the callback returns
[TestClass]
public class VideoPlayerDisposeTests
{
	[TestMethod]
	public void StoppingPlaybackDetachesTheAudioDecoder()
	{
		using var player = new VideoPlayer();
		var path = System.IO.Path.Combine( AppContext.BaseDirectory, "Resources", "Audio", "tone.ogg" );
		Assert.IsTrue( player.native.Play( path, "ogg", false ) );

		var timeout = System.Diagnostics.Stopwatch.StartNew();
		while ( true )
		{
			MainThread.RunQueues();
			var sampler = player.Sound?.sampler;
			if ( sampler is not null )
			{
				sampler.Sample( 1 );
				if ( sampler.GetLastReadSamples().Get( 0 ).LevelMax > 0 )
				{
					player.Stop();
					// The mix thread can still hold the previous snapshot until the next publication.
					for ( int i = 0; i < 10 && sampler.ShouldContinueMixing; i++ )
						sampler.Sample( 1 );
					Assert.IsFalse( sampler.ShouldContinueMixing );
					return;
				}
			}

			Assert.IsTrue( timeout.Elapsed.TotalSeconds < 5, "No audio from the video decoder" );
			System.Threading.Thread.Sleep( 1 );
		}
	}

	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	[TestMethod]
	public void DisposeFromAnotherThreadWaitsForTheMainThread()
	{
#pragma warning disable CA2000 // Disposed on another thread
		var player = new VideoPlayer();
#pragma warning restore CA2000

		System.Threading.Tasks.Task.Run( player.Dispose ).Wait( 10000 );
		Assert.IsTrue( player.native.IsValid, "Dispose tore down the player off the main thread" );

		MainThread.RunQueues();
		Assert.IsFalse( player.native.IsValid );
	}

	[TestMethod]
	public void PresentFromAnotherThreadThrows()
	{
		using var player = new VideoPlayer();

		var present = System.Threading.Tasks.Task.Run( player.Present );
		Assert.ThrowsException<AggregateException>( () => present.Wait( 10000 ) );
	}

	// Play replaces the native decoder state that the main thread's Present and the decoder threads use
	[TestMethod]
	public void ControlsFromAnotherThreadThrow()
	{
		using var player = new VideoPlayer();

		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Play url", () => player.Play( "ftp://example.com/v.webm" ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Play file", () => player.Play( FileSystem.Mounted, "missing.webm" ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Resume", player.Resume );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Pause", player.Pause );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "TogglePause", player.TogglePause );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Seek", () => player.Seek( 1 ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Repeat", () => player.Repeat = true );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Muted", () => player.Muted = true );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Spectrum", () => player.Audio.GetSpectrum() );
	}

	[TestMethod]
	public void GettersWorkFromAnotherThread()
	{
		using var player = new VideoPlayer();

		System.Threading.Tasks.Task.Run( () => _ = player.Duration + player.PlaybackTime + player.Width + player.Height
			+ (player.IsPaused ? 1 : 0) + (player.HasAudio ? 1 : 0) + (player.Repeat ? 1 : 0) + (player.Muted ? 1 : 0) ).Wait();
	}

	[TestMethod]
	public unsafe void DisposeInsideAFrameCallbackWaitsForPresent()
	{
#pragma warning disable CA2000 // Disposed by its own callback
		var player = new VideoPlayer();
#pragma warning restore CA2000
		Assert.IsTrue( player.native.IsValid );

		player.OnTextureData = ( _, _ ) => player.Dispose();

		var pixels = new byte[4];
		fixed ( byte* p = pixels )
		{
			player.OnTextureDataInternal( (IntPtr)p, 1, 1 );
		}

		Assert.IsFalse( player.native.IsValid );
		Assert.IsTrue( player._destroyAfterPresent.IsValid, "Dispose destroyed the native player under its own Update" );

		player.Present();
		Assert.IsFalse( player._destroyAfterPresent.IsValid );
	}

	// Present from inside the callback is still inside the outer Update
	[TestMethod]
	public unsafe void PresentInsideAFrameCallbackKeepsTheDeferredDestroy()
	{
#pragma warning disable CA2000 // Disposed by its own callback
		var player = new VideoPlayer();
#pragma warning restore CA2000

		player.OnTextureData = ( _, _ ) =>
		{
			player.Dispose();
			player.Present();
		};

		var pixels = new byte[4];
		fixed ( byte* p = pixels )
		{
			player.OnTextureDataInternal( (IntPtr)p, 1, 1 );
		}

		Assert.IsTrue( player._destroyAfterPresent.IsValid, "Present destroyed the native player under its own Update" );

		player.Present();
		Assert.IsFalse( player._destroyAfterPresent.IsValid );
	}
}
