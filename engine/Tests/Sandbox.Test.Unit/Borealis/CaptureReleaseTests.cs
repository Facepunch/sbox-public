using Sandbox.Rendering.Bridge;

namespace BorealisTests;

/// <summary>
/// A view's state whose destination went (a bitmap render's bitmap, a resized panel's texture) is taken by the next render
/// or freed before it idles out, unless it's busy or the depth it published still lives.
/// </summary>
[TestClass, DoNotParallelize]
public class CaptureReleaseTests
{
	const ulong Frame = 1000;
	static readonly long Now = System.Diagnostics.Stopwatch.GetTimestamp();

	[TestMethod]
	public void OnlyIdleSingleUseCopiesExpireEarly()
	{
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame + 1, Now, singleUseCopy: true ) );
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame, Now, singleUseCopy: true ) );
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame - 4, Now, singleUseCopy: true ) );
		Assert.IsTrue( SceneBridge.Freeable( false, false, false, Frame, Frame - 5, Now, singleUseCopy: true ) );
		Assert.IsFalse( SceneBridge.Freeable( true, false, false, Frame, Frame - 5, Now, singleUseCopy: true ) );
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame - 5, Now ) );
	}

	[TestMethod]
	public void ADisposedBitmapIsGone()
	{
		var bitmap = new Bitmap( 4, 4 );
		Assert.IsFalse( SceneBridge.Gone( bitmap, null ), "a bitmap still in use" );
		bitmap.Dispose();
		Assert.IsTrue( SceneBridge.Gone( bitmap, null ), "disposed: the next bitmap render takes its state" );
		Assert.IsTrue( SceneBridge.Gone( null, null ), "collected" );
	}

	/// <summary>Draws read a capture's depth through its depth target while that lives: its colour going isn't enough.</summary>
	[TestMethod]
	public void LivePublishedDepthKeepsTheState()
	{
		var colour = new Bitmap( 4, 4 );
		var depth = new Bitmap( 4, 4 );
		colour.Dispose();
		Assert.IsFalse( SceneBridge.Gone( colour, depth ), "its published depth still lives" );
		Assert.IsFalse( SceneBridge.Freeable( false, false, SceneBridge.Gone( colour, depth ), Frame, Frame - 5, Now ) );
		depth.Dispose();
		Assert.IsTrue( SceneBridge.Gone( colour, depth ), "both gone" );
	}

	[TestMethod]
	public void AGoneDestinationsStateIsFreedAfterItsFrame()
	{
		Assert.IsFalse( SceneBridge.Freeable( false, false, true, Frame, Frame, Now ), "rendered this frame" );
		Assert.IsFalse( SceneBridge.Freeable( false, false, true, Frame, Frame - 1, Now ), "rendered last frame, which may still draw" );
		Assert.IsTrue( SceneBridge.Freeable( false, false, true, Frame, Frame - 2, Now ), "before that, ahead of idling out" );
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame - 2, Now ), "a destination still there waits to idle out" );
		var longAgo = Now - (long)(2 * CaptureIdlePolicy.Seconds * System.Diagnostics.Stopwatch.Frequency);
		Assert.IsFalse( SceneBridge.Freeable( false, false, true, Frame, Frame + 3, longAgo ), "a last frame ahead of this one (another thread's) doesn't wrap around" );
		Assert.IsFalse( SceneBridge.Freeable( false, false, false, Frame, Frame + 3, longAgo ), "nor idles it out" );
	}

	/// <summary>One recording, or with a child unfinished (a capture finishing later), is never freed, whatever went.</summary>
	[TestMethod]
	public void ABusyStateIsntFreed()
	{
		var longAgo = Now - (long)(2 * CaptureIdlePolicy.Seconds * System.Diagnostics.Stopwatch.Frequency);
		Assert.IsFalse( SceneBridge.Freeable( true, false, true, Frame, Frame - 2, Now ), "destination gone" );
		Assert.IsFalse( SceneBridge.Freeable( true, true, false, Frame, Frame - 2, Now ), "camera gone" );
		Assert.IsFalse( SceneBridge.Freeable( true, false, false, Frame + 10 * CaptureIdlePolicy.Frames, Frame, longAgo ), "idle" );
		Assert.IsTrue( SceneBridge.Freeable( false, false, false, Frame + 10 * CaptureIdlePolicy.Frames, Frame, longAgo ), "idle, done" );
	}
}
