using System;
using System.Linq;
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
	/// A texture that took another's place while the render thread drew reads back as the other right away, before the
	/// frame is joined: a compile that copies a texture's pixels gets the ones it was just reloaded with.
	/// </summary>
	[TestMethod]
	public void AReadbackSeesATextureReplacedDuringTheDrawing()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		var pixels = new byte[16 * 16 * 4];
		for ( int i = 0; i < pixels.Length; i += 4 ) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (10, 20, 30, 255);
		using var original = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
		using var replaced = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).WithData( new byte[16 * 16 * 4] ).Finish();
		backend.ReadPixels( original );
		backend.ReadPixels( replaced );

		using var drawing = new ManualResetEventSlim();
		using var go = new ManualResetEventSlim();
		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () =>
		{
			drawing.Set();
			go.Wait( 5000 );
		} ), "handed over" );

		Assert.IsTrue( drawing.Wait( 5000 ), "the render thread draws" );
		backend.Adopt( original, replaced );
		Assert.AreEqual( 1, backend.ReleasesDeferred, "adopted after the drawing" );
		go.Set();

		Assert.AreEqual( new Color32( 10, 20, 30, 255 ), backend.ReadPixels( replaced )[0], "read as it is now" );
		backend.FollowFrame();
		Assert.AreEqual( new Color32( 10, 20, 30, 255 ), backend.ReadPixels( replaced )[0], "and after the join" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	/// <summary>
	/// The main thread's first upload after a drawing that threw joins the frame from inside beginning its list of uploads, and
	/// the join adopts a texture the game replaced while it drew (a copy, recorded with the uploads): the copy reaches the
	/// texture, and what's destroyed afterwards is freed. Before, the join's copy began a list of uploads and the upload that
	/// joined began another over it, leaving the first recording and unreferenced, so nothing destroyed after it was ever freed
	/// (video memory grew each play session after a mount was re-enabled at run time, 2026-12-03).
	/// </summary>
	[TestMethod]
	public void AnAdoptAtTheJoinKeepsItsUploads()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		var pixels = new byte[16 * 16 * 4];
		for ( int i = 0; i < pixels.Length; i += 4 ) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (10, 20, 30, 255);
		using var original = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).WithData( pixels ).Finish();
		using var replacement = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).Finish();
		using var written = Texture.Create( 8, 8, ImageFormat.RGBA8888 ).WithData( new byte[8 * 8 * 4] ).Finish();
		backend.ReadPixels( original );
		backend.ReadPixels( written );

		using var drawing = new ManualResetEventSlim();
		using var go = new ManualResetEventSlim();
		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () =>
		{
			drawing.Set();
			go.Wait( 5000 );
			throw new InvalidOperationException( "the frame's drawing failed" );
		} ), "handed over" );

		Assert.IsTrue( drawing.Wait( 5000 ), "the render thread draws" );
		backend.Adopt( original, replacement );
		Assert.AreEqual( 1, backend.ReleasesDeferred, "adopted after the drawing" );
		go.Set();
		Assert.IsTrue( SpinWait.SpinUntil( () => !backend.Drawing, 5000 ), "the drawing threw" );

		// Begins the list of uploads, which joins the frame first
		Assert.IsTrue( backend.Update( written, pixels.AsSpan( 0, 8 * 8 * 4 ), 0, 0, 0, 8, 8, 1 ), "written" );
		Assert.IsFalse( backend.FrameAhead, "joined" );
		Assert.AreEqual( 1, backend.FramesFailedOnThread );
		Assert.AreEqual( 0, backend.ReleasesDeferred, "adopted at the join" );

		// Destroyed after the join, and freed once the GPU is past it
		const int side = 1024;
		using ( var destroyed = Texture.Create( side, side, ImageFormat.RGBA8888 ).WithData( new byte[side * side * 4] ).Finish() )
		{
			backend.ReadPixels( destroyed );
			RenderBackend.ReleaseEverywhere( destroyed );
		}

		Assert.IsTrue( backend.Device.RetiringBytes >= side * side * 4, "the destroyed texture's memory waits for the GPU" );
		for ( int frame = 0; frame < 8; frame++ )
		{
			Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () => { } ), "handed over" );
			backend.FollowFrame();
		}

		Assert.IsTrue( backend.Device.RetiringBytes < side * side * 4, $"the destroyed texture's memory was freed ({backend.Device.RetiringBytes} bytes still retiring)" );

		var expected = Enumerable.Repeat( new Color32( 10, 20, 30, 255 ), 16 * 16 ).ToArray();
		CollectionAssert.AreEqual( expected, backend.ReadPixels( replacement ), "the join's copy reached the replacement" );
		CollectionAssert.AreEqual( expected.Take( 8 * 8 ).ToArray(), backend.ReadPixels( written ), "and the upload its texture" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}

	[TestMethod]
	public void ScreenshotLeavesTheLastFramePresentable()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		Assert.IsTrue( harness.Window.Present( Color.Black, true, static () => { } ) );
		var output = backend.TextureOf( harness.Window.Target );
		backend.ReadBytes( harness.Window.Target );
		Assert.IsTrue( harness.Window.PresentAgain( backend.Device, output ) );
		backend.Device.WaitIdle();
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

	/// <summary>
	/// Replacing an unused placeholder with <see cref="Texture.CopyFrom"/> and drawing it on the main thread while the render
	/// thread draws (a spawn-menu thumbnail loaded from cache or PNG during a frame) keeps the new backing across the join
	/// instead of letting the deferred release from CopyFrom destroy it after Make already forgot InitialPixels.
	/// </summary>
	[TestMethod]
	public void CopyFromAndUseWhileDrawingKeepsTheNewBacking()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;

		const int size = 16;
		var red = new byte[size * size * 4];
		for ( int i = 0; i < red.Length; i += 4 ) (red[i], red[i + 1], red[i + 2], red[i + 3]) = (255, 0, 0, 255);
		var green = new byte[size * size * 4];
		for ( int i = 0; i < green.Length; i += 4 ) (green[i], green[i + 1], green[i + 2], green[i + 3]) = (0, 255, 0, 255);

		// Case 1: placeholder was never used yet; CopyFrom queues a deferred release, then UI paints it in the same frame.
		using var unusedPlaceholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
		// Case 2: placeholder already had a backing before CopyFrom; the deferred release must still drop that old backing.
		using var usedPlaceholder = Texture.Create( 1, 1 ).WithData( new byte[4] ).Finish();
		Assert.AreEqual( new Color32( 0, 0, 0, 0 ), backend.ReadPixels( usedPlaceholder )[0], "old backing made" );

		using var drawing = new ManualResetEventSlim();
		using var go = new ManualResetEventSlim();
		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () =>
		{
			drawing.Set();
			go.Wait( 5000 );
		} ), "handed over" );

		Assert.IsTrue( drawing.Wait( 5000 ), "the render thread draws" );

		using ( var loaded = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( red ).Finish() )
		{
			unusedPlaceholder.CopyFrom( loaded );
		}

		// UI paints unusedPlaceholder during the same frame; Make consumes InitialPixels on the single-device path.
		var index = backend.TextureIndex( unusedPlaceholder );
		Assert.IsTrue( index > 0, "new backing made while drawing" );
		if ( unusedPlaceholder.InitialPixels is { } remaining ) unusedPlaceholder.ForgetInitialPixels( remaining );

		using ( var loaded2 = Texture.Create( size, size, ImageFormat.RGBA8888 ).WithData( green ).Finish() )
		{
			usedPlaceholder.CopyFrom( loaded2 );
		}

		go.Set();
		backend.FollowFrame();

		Assert.AreEqual( 0, backend.ReleasesDeferred, "deferred releases drained at the join" );
		Assert.AreEqual( index, backend.TextureIndex( unusedPlaceholder ), "the new backing survived the join" );
		Assert.AreEqual( new Color32( 255, 0, 0, 255 ), backend.ReadPixels( unusedPlaceholder )[size * size / 2], "replacement pixels kept" );
		Assert.AreEqual( new Color32( 0, 255, 0, 255 ), backend.ReadPixels( usedPlaceholder )[size * size / 2], "old backing replaced at the join" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}
}
