using System;

namespace EngineTests;

// A frame callback runs inside the native player's Update, which keeps using the player after the callback returns
[TestClass]
public class VideoPlayerDisposeTests
{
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
