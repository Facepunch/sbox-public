using System;
using System.Threading;

namespace EngineTests;

/// <summary>
/// The game window's render thread on Borealis.Vulkan under failure (docs/reference/borealis-render-thread.md): a hidden SDL window
/// with a swap chain, frames handed to the render thread, and the main thread's join of them when the frame's drawing is
/// slow, throws, or the window presents its last frame again meanwhile.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RenderThreadFailureTests
{
	/// <summary>A backend that follows frames and presents, with a hidden window on it at 320x240.</summary>
	sealed class Harness : IDisposable
	{
		public BorealisVulkanRenderBackend Backend;
		public BorealisVulkanWindow Window;
		global::Borealis.Sdl.SdlWindow sdl;

		public static Harness Create()
		{
			TestGraphics.Require();
			if ( !BorealisVulkanFrameThread.Draws ) Assert.Inconclusive( "The render thread is off in this process" );
			if ( !global::Borealis.Sdl.Sdl.TryInit( out var error ) ) Assert.Inconclusive( error );
			ThreadSafe.MarkMainThread();

			var harness = new Harness();
			try
			{
				harness.sdl = new global::Borealis.Sdl.SdlWindow( new global::Borealis.Sdl.SdlWindowOptions { Title = "Borealis render thread test", Width = 320, Height = 240, Hidden = true } );
				harness.Backend = BorealisVulkanRenderBackend.Create( validation: true, presentation: true, frames: true );
				harness.Window = new BorealisVulkanWindow( harness.Backend, harness.sdl.Handle, vsync: false );
				Assert.IsTrue( harness.Window.Update( new Vector2( 320, 240 ) ), "the window has a size" );
				return harness;
			}
			catch
			{
				harness.Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			try
			{
				Backend?.StopFrameThread();
				Window?.PresentAhead();
				Backend?.Device.WaitIdle();
			}
			finally
			{
				Window?.Dispose();
				Backend?.Dispose();
				sdl?.Dispose();
			}
		}
	}

	/// <summary>
	/// The main thread joins a frame while the render thread still draws it (its first use of the device in the next frame):
	/// the render thread still acquires the window's next image afterwards. Before, the join forgot the window before it
	/// waited, so the render thread found none and the acquire fell back to the main thread's frame.
	/// </summary>
	[TestMethod]
	public void AnEarlyJoinLeavesTheAcquireToTheRenderThread()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		using var release = new ManualResetEventSlim();
		using var timer = new Timer( _ => release.Set(), null, 300, Timeout.Infinite );

		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () => release.Wait( 5000 ) ), "handed over" );
		backend.FollowFrame();

		Assert.IsFalse( backend.FrameAhead, "joined" );
		Assert.IsTrue( harness.Window.AcquiredAhead, "the render thread acquired the next image" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// The frame's drawing throws on the render thread: the main thread's join says it rather than throwing it into whatever
	/// used the device first, still releases what was released while it drew, and the next frame hands over and starts its
	/// device frame as usual. Before, the join threw before any of the frame's end, and nothing did it later.
	/// </summary>
	[TestMethod]
	public void ADrawThatThrowsStillEndsTheFrame()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		var pixels = new byte[16 * 16 * 4];
		using var texture = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
		backend.ReadPixels( texture );

		using var drawing = new ManualResetEventSlim();
		using var go = new ManualResetEventSlim();
		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () =>
		{
			drawing.Set();
			go.Wait( 5000 );
			throw new InvalidOperationException( "the frame's drawing failed" );
		} ), "handed over" );

		Assert.IsTrue( drawing.Wait( 5000 ), "the render thread draws" );
		RenderBackend.ReleaseEverywhere( texture );
		Assert.AreEqual( 1, backend.ReleasesDeferred, "released after the drawing" );
		go.Set();

		var deviceFrame = backend.Device.FrameNumber;
		backend.FollowFrame();
		Assert.IsFalse( backend.FrameAhead, "joined" );
		Assert.AreEqual( 1, backend.FramesFailedOnThread );
		Assert.AreEqual( 0, backend.ReleasesDeferred, "what was released while it drew went at the join" );
		Assert.AreEqual( deviceFrame, backend.Device.FrameNumber, "no device frame started behind the drawing that threw" );

		// The next frame
		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () => { } ), "handed over again" );
		backend.FollowFrame();
		Assert.AreEqual( deviceFrame + 1, backend.Device.FrameNumber, "the next frame's device frame started on the render thread" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// The window presenting its last frame again while the main thread is away fails after it began its list (the copy or
	/// the submit throws): the list is given up rather than left recording, and the image it acquired stays for the next
	/// frame. Before, the list stayed recording, carried from frame to frame with the device's gate held.
	/// </summary>
	[TestMethod]
	public void APresentAgainThatThrowsGivesUpItsList()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		Assert.IsTrue( harness.Window.Present( Color.Black, true, static () => { } ), "a frame was presented" );
		var output = backend.TextureOf( harness.Window.Target );

		global::Borealis.Vulkan.CommandList recording = null;
		BorealisVulkanWindow.RecordingPresentAgainForTests = list =>
		{
			recording = list;
			throw new InvalidOperationException( "the copy failed" );
		};

		try
		{
			Assert.ThrowsException<InvalidOperationException>( () => harness.Window.PresentAgain( backend.Device, output ) );
		}
		finally
		{
			BorealisVulkanWindow.RecordingPresentAgainForTests = null;
		}

		Assert.IsNotNull( recording, "the list was recorded" );
		Assert.IsFalse( recording.IsRecording, "and given up" );
		Assert.IsTrue( harness.Window.AcquiredAhead, "the image it acquired is the next frame's" );

		// Presented again as usual afterwards, once the image held is presented
		harness.Window.PresentAhead();
		Assert.IsTrue( harness.Window.PresentAgain( backend.Device, output ), "presented again" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// The main thread lets go of the window's target while the frame thread may present it again (a frame handed over, the
	/// main thread away): nothing presents for that hand-over afterwards, and a tick going on finishes before the target goes.
	/// </summary>
	[TestMethod]
	public void ReleasingTheTargetStopsPresentingAgain()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		var keepAfter = BorealisVulkanRenderBackend.KeepPresentingAfter;
		var keepEvery = BorealisVulkanRenderBackend.KeepPresentingEvery;
		if ( !BorealisVulkanRenderBackend.KeepPresenting ) Assert.Inconclusive( "Keep presenting is off in this process" );
		BorealisVulkanRenderBackend.KeepPresentingAfter = TimeSpan.FromMilliseconds( 10 );
		BorealisVulkanRenderBackend.KeepPresentingEvery = TimeSpan.FromMilliseconds( 10 );
		try
		{
			// A frame drawn into the target, so there's an output to present again
			Assert.IsTrue( harness.Window.Present( Color.Black, true, static () => { } ), "a frame was presented" );
			Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, static () => { } ), "handed over" );

			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( backend.FramesPresentedAgain == 0 && clock.Elapsed < TimeSpan.FromSeconds( 5 ) ) Thread.Sleep( 1 );
			Assert.IsTrue( backend.FramesPresentedAgain > 0, "presented again while the main thread was away" );

			harness.Window.ReleaseTarget();
			var after = backend.FramesPresentedAgain;
			Thread.Sleep( 200 );
			Assert.AreEqual( after, backend.FramesPresentedAgain, "nothing presented again once the target was released" );
			backend.FollowFrame();
		}
		finally
		{
			BorealisVulkanRenderBackend.KeepPresentingAfter = keepAfter;
			BorealisVulkanRenderBackend.KeepPresentingEvery = keepEvery;
		}

		Assert.AreEqual( 0, backend.ValidationErrors );
	}
}
