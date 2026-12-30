using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Sdl;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// Borealis.Sdl's windows under Borealis.Vulkan: a hidden window, a swap chain on SDL's own Vulkan surface, frames presented
/// through a resize. Inconclusive where there's no SDL3, no display or no Vulkan 1.3 GPU.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SdlWindowTests
{
	[TestMethod]
	public void SwapChainOnHiddenWindowPresentsAndResizes()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			Assert.IsFalse( window.Visible );
			Assert.IsTrue( window.IsVulkan );
			AssertSize( (320, 240), window.PixelSize );
			Assert.AreSame( window, Sdl.FindWindow( window.Id ) );

			var extensions = Sdl.VulkanInstanceExtensions;
			CollectionAssert.Contains( extensions.ToArray(), "VK_KHR_surface" );

			using ( var device = CreateDevice( extensions, errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } ) )
				{
					AssertSize( window.PixelSize, (swapChain.Width, swapChain.Height) );
					Present( device, swapChain, new Vector4( 1, 0, 0, 1 ) );

					window.SetPixelSize( 400, 300 );
					Sdl.PumpEvents();
					AssertSize( (400, 300), window.PixelSize );
					Assert.IsTrue( window.Resized, "No pixel size event after resizing" );
					window.Resized = false;

					var (w, h) = window.PixelSize;
					swapChain.Resize( w, h );
					AssertSize( (400, 300), (swapChain.Width, swapChain.Height) );
					Present( device, swapChain, new Vector4( 0, 1, 0, 1 ) );
				}

				device.WaitIdle();
			}

			window.Dispose();
			Assert.IsNull( Sdl.FindWindow( window.Id ) );
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A swap chain asked for HDR and back while it presents: it gets an HDR format where the surface has one, stays sRGB
	/// where it doesn't, and is sRGB after.
	/// </summary>
	[TestMethod]
	public void SwapChainGoesInAndOutOfHdr()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl HDR test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( [.. Sdl.VulkanInstanceExtensions, "VK_EXT_swapchain_colorspace"], errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, Linear = true } ) )
				{
					Assert.AreEqual( SwapChainColorSpace.Srgb, swapChain.ColorSpace );
					Present( device, swapChain, new Vector4( 1, 0, 0, 1 ) );

					swapChain.SetHdr( true );
					Console.WriteLine( $"HDR swap chain: {swapChain.ColorSpace}" );
					Present( device, swapChain, new Vector4( 0, 1, 0, 1 ) );

					swapChain.SetHdr( false );
					Assert.AreEqual( SwapChainColorSpace.Srgb, swapChain.ColorSpace );
					Present( device, swapChain, new Vector4( 0, 0, 1, 1 ) );
				}

				device.WaitIdle();
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// Presents queued on the swap chain's own thread (<see cref="SwapChain.PresentOnThread"/>, as the game window's are):
	/// frames go through a resize with validation seeing nothing wrong, and the thread stops when the swap chain goes.
	/// </summary>
	[TestMethod]
	public void PresentsOnThreadThroughAResize()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl present thread test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, PresentMode = PresentMode.Immediate } );
				using ( swapChain )
				{
					swapChain.PresentOnThread = true;
					for ( int i = 0; i < 20; i++ ) Present( device, swapChain, new Vector4( i % 2, 0, 1, 1 ) );
					Assert.IsTrue( swapChain.PresentThreadRunning, "presents went to the swap chain's thread" );

					swapChain.Resize( 400, 300 );
					for ( int i = 0; i < 20; i++ ) Present( device, swapChain, new Vector4( 0, i % 2, 1, 1 ) );
				}

				device.WaitIdle();
				Assert.IsFalse( swapChain.PresentThreadRunning, "the present thread stops with its swap chain" );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// Each acquire's fence says whether the window system gave the image back (what the hang watch notes for an image the
	/// GPU waits for). With <see cref="SwapChain.WaitsForImages"/> the submission for the image waits for it on the CPU, so
	/// it's back by the time the GPU sees the submission; frames go on either way, presented on the swap chain's thread, with
	/// validation seeing nothing wrong.
	/// </summary>
	[TestMethod]
	public void AcquiresSayWhetherTheirImageCameBack()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl acquire test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, PresentMode = PresentMode.Immediate } ) )
				{
					swapChain.PresentOnThread = true;
					swapChain.WaitsForImages = false;
					for ( int i = 0; i < 10; i++ ) Present( device, swapChain, new Vector4( i % 2, 0, 1, 1 ) );

					swapChain.WaitsForImages = true;
					device.BeginFrame();
					Assert.IsTrue( swapChain.Acquire( out var image ) );
					var described = swapChain.DescribeAcquires();
					StringAssert.Contains( described, "not submitted for yet" );
					StringAssert.Contains( described, "given back" );
					var list = device.BeginCommandList( QueueType.Graphics, "Frame" );
					list.Barrier( TextureBarrier.Transition( image, ImageLayout.Undefined, ImageLayout.Present, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
					device.Submit( list, swapChain: swapChain );
					// Listed only while the GPU hasn't finished the submission
					var submitted = swapChain.DescribeAcquires();
					Assert.IsFalse( submitted.Contains( "NOT given back" ), submitted );
					swapChain.Present();

					for ( int i = 0; i < 20; i++ ) Present( device, swapChain, new Vector4( 0, i % 2, 1, 1 ) );
				}

				device.WaitIdle();
				Assert.IsFalse( device.IsLost );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A frame presented with nothing submitted for its image, and one submitted for twice, would leave the queue waiting on a
	/// semaphore nothing signals (the GPU's watchdog then resets the device, as Construct's load did one time in ten): the
	/// present submits an empty frame for the image, and the second submission goes as an ordinary one. Both are counted and
	/// validation sees nothing wrong.
	/// </summary>
	[TestMethod]
	public void PresentsWithoutOrWithRepeatedSubmissionsDontHang()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } ) )
				{
					// Nothing submitted for the image
					device.BeginFrame();
					Assert.IsTrue( swapChain.Acquire( out _ ) );
					swapChain.Present();
					Assert.AreEqual( 1, swapChain.PresentsWithoutSubmit );

					// Submitted for twice
					device.BeginFrame();
					Assert.IsTrue( swapChain.Acquire( out var image ) );
					var list = device.BeginCommandList( QueueType.Graphics, "First" );
					list.Barrier( TextureBarrier.Transition( image, ImageLayout.Undefined, ImageLayout.Present, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
					device.Submit( list, swapChain: swapChain );
					device.Submit( device.BeginCommandList( QueueType.Graphics, "Second" ), swapChain: swapChain );
					swapChain.Present();
					Assert.AreEqual( 1, swapChain.RepeatedSubmits );

					// And frames go on
					Present( device, swapChain, new Vector4( 0, 0, 1, 1 ) );
				}

				device.WaitIdle();
				Assert.IsFalse( device.IsLost );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A submission for a swap chain image that Vulkan refuses leaves the swap chain as it was: the present that follows
	/// clears the image itself rather than waiting for a semaphore the refused submission would have signalled (which nothing
	/// ever signals), and frames go on.
	/// </summary>
	[TestMethod]
	public void ARefusedSubmissionForAnImageStillPresents()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } ) )
				{
					device.BeginFrame();
					Assert.IsTrue( swapChain.Acquire( out var image ) );
					var list = device.BeginCommandList( QueueType.Graphics, "Refused" );
					list.Barrier( TextureBarrier.Transition( image, ImageLayout.Undefined, ImageLayout.Present, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
					device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory;
					Assert.ThrowsException<GpuException>( () => device.Submit( list, swapChain: swapChain ) );
					device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.Success;

					swapChain.Present();
					Assert.AreEqual( 1, swapChain.PresentsWithoutSubmit, "the present cleared the image itself" );
					Present( device, swapChain, new Vector4( 0, 0, 1, 1 ) );
				}

				device.WaitIdle();
				Assert.IsFalse( device.IsLost );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A swap chain that fails after its Vulkan swap chain is made (here registering its second image) undoes what it made, in
	/// reverse: the images, their semaphores, the chain and then the surface, so validation finds nothing left or destroyed out
	/// of order, and a swap chain made again for the window presents.
	/// </summary>
	[TestMethod]
	public void ASwapChainThatFailsPartWayLeavesNothingBehind()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				var textures = device.Textures.Count;
				SwapChain.ImageTakenForTests = i =>
				{
					if ( i == 1 ) throw new InvalidOperationException( "Failed on purpose" );
				};

				try
				{
					Assert.ThrowsException<InvalidOperationException>( () => device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } ) );
				}
				finally
				{
					SwapChain.ImageTakenForTests = null;
				}

				Assert.AreEqual( textures, device.Textures.Count, "the images it registered are gone" );

				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } ) )
				{
					Present( device, swapChain, new Vector4( 0, 1, 0, 1 ) );
				}

				device.WaitIdle();
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// Several frames acquired and presented in one device frame, as the game window does when it presents its last frame
	/// again while the game is busy: each acquire takes a semaphore no pending acquire or submission holds, so validation sees
	/// no semaphore reused while in use, and only a few are made.
	/// </summary>
	[TestMethod]
	public void SeveralPresentsInOneDeviceFrameReuseNoSemaphoreInUse()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			using ( var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors ) )
			{
				using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, PresentMode = PresentMode.Immediate } ) )
				{
					swapChain.PresentOnThread = true;
					device.BeginFrame();
					var frame = device.FrameNumber;
					for ( int i = 0; i < 12; i++ ) PresentInThisFrame( device, swapChain, new Vector4( i % 2, 0, 1, 1 ) );
					Assert.AreEqual( frame, device.FrameNumber, "every present in the one device frame" );
					Assert.IsTrue( swapChain.AcquireSemaphoreCount <= device.FramesInFlight + swapChain.ImageCount, $"{swapChain.AcquireSemaphoreCount} acquire semaphores made, for {device.FramesInFlight} frames in flight and {swapChain.ImageCount} images" );

					// And frames go on as before
					for ( int i = 0; i < 4; i++ ) Present( device, swapChain, new Vector4( 0, 1, 0, 1 ) );
				}

				device.WaitIdle();
				Assert.IsFalse( device.IsLost );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A backlog of presents in one device frame stops making acquire semaphores at one per frame in flight and image and
	/// waits for the oldest instead; if that wait takes the device as lost, the acquire throws rather than going on to wait
	/// for and reset its image's fence.
	/// </summary>
	[TestMethod]
	public void ABacklogOfPresentsWaitsAtTheCapAndALossInTheWaitThrows()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl test", Width = 320, Height = 240, Hidden = true } );
			using var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors );
			using ( var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, PresentMode = PresentMode.Immediate } ) )
			{
				swapChain.BacklogForTests = true;
				var cap = device.FramesInFlight + swapChain.ImageCount;
				var waits = 0;
				swapChain.CapWaitedForTests = () => waits++;
				device.BeginFrame();
				for ( int i = 0; i < cap + 3; i++ ) PresentInThisFrame( device, swapChain, new Vector4( 0, 0, 1, 1 ) );
				Assert.AreEqual( cap, swapChain.AcquireSemaphoreCount, $"acquire semaphores for {device.FramesInFlight} frames in flight and {swapChain.ImageCount} images" );
				Assert.IsTrue( waits >= 3, $"{waits} waits at the cap" );

				// The wait at the cap timing out: the device is taken as lost in it
				swapChain.CapWaitedForTests = () => device.MarkLost( "the test's wait at the acquire cap timed out" );
				Assert.ThrowsException<GpuException>( () => swapChain.Acquire( out _ ) );
				Assert.AreEqual( cap, swapChain.AcquireSemaphoreCount );
			}

			Assert.IsTrue( device.IsLost );
		}
		finally
		{
			Sdl.Quit();
		}
	}

	/// <summary>
	/// A resize or dispose whose wait for the GPU times out (taking the device as lost on a host timeout) keeps the images and
	/// semaphores submitted work may still use: the resize throws, and the dispose leaves them to the device's teardown,
	/// which destroys them, once each, after the GPU finishes. Both destroyed them after the timed-out wait before.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AResizeOrDisposeWhoseWaitTimesOutKeepsTheImages()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl hang test", Width = 320, Height = 240, Hidden = true } );
			using var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors );
			using var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240 } );
			Present( device, swapChain, new Vector4( 1, 0, 0, 1 ) );
			var images = swapChain.ImageCount;

			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
			device.HangSeconds = 1;
			if ( DeviceLostTests.Stall( device, buffer ) is not { } stall ) Assert.Inconclusive( "No separate compute queue" );
			else
			{
				var finished = false;
				try
				{
					// The resize's wait for the GPU times out
					Assert.ThrowsException<GpuException>( () => swapChain.Resize( 400, 300 ) );
					Assert.IsTrue( device.IsHung );
					Assert.AreEqual( (320, 240, images), (swapChain.Width, swapChain.Height, swapChain.ImageCount), "the resize kept the images" );

					swapChain.Dispose();
					Assert.AreEqual( images, swapChain.ImageCount, "the dispose kept the images" );
				}
				finally
				{
					finished = DeviceLostTests.SignalStall( device, stall );
				}

				Assert.IsTrue( finished, "the stalled list finished once signalled" );
				device.Dispose();
				Assert.IsTrue( device.IsTornDown );
				Assert.AreEqual( 0, swapChain.ImageCount, "the teardown destroyed the images" );
			}
		}
		finally
		{
			Sdl.Quit();
		}

		lock ( errors ) Assert.IsTrue( errors.Count == 1 && errors[0].StartsWith( "Borealis.Vulkan.DeviceLost:" ), "Errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// The hang watch reads each acquired image's fence (<see cref="SwapChain.DescribeAcquires"/>) from its own thread while
	/// the frame thread acquires, resizes (which replaces an unsubmitted acquire's fence) and disposes swap chains: it skips a
	/// slot the frame thread is changing rather than reading a fence being reset or destroyed, and the frames go on.
	/// Validation sees no destroyed fence read and no fence used on two threads at once.
	/// </summary>
	[TestMethod]
	[Timeout( 180_000 )]
	public void TheHangWatchReadsAcquiresWhileTheyChange()
	{
		if ( !SdlLibrary.IsAvailable ) Missing.Display( "No SDL3 library" );
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		if ( !Sdl.TryInit( out var error ) ) Missing.Display( error );

		var errors = new List<string>();
		try
		{
			using var window = new SdlWindow( new SdlWindowOptions { Title = "Borealis.Sdl hang watch test", Width = 320, Height = 240, Hidden = true } );
			using var device = CreateDevice( Sdl.VulkanInstanceExtensions, errors );
			SwapChain watched = null;
			var stop = false;
			long reads = 0;
			var watch = new System.Threading.Thread( () =>
			{
				while ( !System.Threading.Volatile.Read( ref stop ) )
				{
					System.Threading.Volatile.Read( ref watched )?.DescribeAcquires();
					System.Threading.Interlocked.Increment( ref reads );
				}
			} )
			{ IsBackground = true, Name = "Watch" };
			watch.Start();

			var frames = 0;
			try
			{
				for ( int chain = 0; chain < 12; chain++ )
				{
					var swapChain = device.CreateSwapChain( new SwapChainInfo { Surface = SurfaceSource.Custom( window.CreateVulkanSurface ), Width = 320, Height = 240, PresentMode = PresentMode.Immediate } );
					System.Threading.Volatile.Write( ref watched, swapChain );
					for ( int i = 0; i < 8; i++ )
					{
						Present( device, swapChain, new Vector4( i % 2, 0, 1, 1 ) );
						frames++;

						// An acquire never submitted for: the resize remakes its fence, under the watch
						device.BeginFrame();
						Assert.IsTrue( swapChain.Acquire( out _ ) );
						swapChain.Resize( 320, 240 );
					}

					// Disposed with one acquired, its fence armed
					device.BeginFrame();
					Assert.IsTrue( swapChain.Acquire( out _ ) );
					swapChain.Dispose();
				}
			}
			finally
			{
				System.Threading.Volatile.Write( ref stop, true );
				watch.Join();
			}

			Assert.AreEqual( 12 * 8, frames, "the frames went on" );
			Assert.IsTrue( System.Threading.Interlocked.Read( ref reads ) > 100, $"{reads} reads by the watch" );
			device.WaitIdle();
		}
		finally
		{
			Sdl.Quit();
		}

		Assert.AreEqual( 0, errors.Count, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>A presenting device with SDL's instance extensions and validation on; inconclusive without one.</summary>
	static Device CreateDevice( IReadOnlyList<string> extensions, List<string> errors )
	{
		try
		{
			return Device.Create( new DeviceOptions
			{
				ApplicationName = "Borealis.Sdl test",
				Validation = true,
				InstanceExtensions = extensions,
				Message = m =>
				{
					if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" );
				},
			} );
		}
		catch ( GpuException e )
		{
			Missing.Gpu( e.Message );
			return null;
		}
	}

	static void Present( Device device, SwapChain swapChain, Vector4 color )
	{
		device.BeginFrame();
		PresentInThisFrame( device, swapChain, color );
	}

	static void PresentInThisFrame( Device device, SwapChain swapChain, Vector4 color )
	{
		Assert.IsTrue( swapChain.Acquire( out var image ), "No image to draw into" );

		var list = device.BeginCommandList( QueueType.Graphics, "Clear window" );
		list.Barrier( TextureBarrier.Transition( image, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.Transfer, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.ClearTexture( image, color );
		list.Barrier( TextureBarrier.Transition( image, ImageLayout.CopyDestination, ImageLayout.Present, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
		device.Submit( list, swapChain: swapChain );
		swapChain.Present();
	}

	/// <summary>Sizes in pixels, allowing a pixel of rounding where a window unit is more than one pixel.</summary>
	static void AssertSize( (int Width, int Height) expected, (int Width, int Height) actual )
	{
		Assert.IsTrue( Math.Abs( expected.Width - actual.Width ) <= 1 && Math.Abs( expected.Height - actual.Height ) <= 1, $"Expected {expected}, got {actual}" );
	}

	[TestMethod]
	public unsafe void TranslatesRawEvents()
	{
		var raw = new byte[Sdl.RawEventSize];
		Assert.AreEqual( 128, raw.Length );

		fixed ( byte* p = raw )
		{
			// SDL_KeyboardEvent: Escape down with left shift, in window 7
			Write( p, 0, 0x300u );
			Write( p, 8, 1234ul );
			Write( p, 16, 7u );
			Write( p, 24, 41 );
			Write( p, 28, 27u );
			Write( p, 32, (ushort)0x0001 );
			p[36] = 1;
			var key = Sdl.Translate( (nint)p );
			Assert.AreEqual( SdlEventKind.KeyDown, key.Kind );
			Assert.AreEqual( SdlKey.Escape, key.Key );
			Assert.AreEqual( 27u, key.Keycode );
			Assert.AreEqual( 7u, key.WindowId );
			Assert.AreEqual( 1234ul, key.Timestamp );
			Assert.IsTrue( (key.Modifiers & SdlKeyModifiers.Shift) != 0 );
			Assert.IsFalse( key.Repeat );

			// SDL_WindowEvent: pixel size changed to 640x480
			raw.AsSpan().Clear();
			Write( p, 0, 0x207u );
			Write( p, 16, 3u );
			Write( p, 20, 640 );
			Write( p, 24, 480 );
			var size = Sdl.Translate( (nint)p );
			Assert.AreEqual( SdlEventKind.WindowPixelSizeChanged, size.Kind );
			Assert.AreEqual( (3u, 640, 480), (size.WindowId, size.Width, size.Height) );

			// SDL_MouseWheelEvent, flipped: reported as the user moved it
			raw.AsSpan().Clear();
			Write( p, 0, 0x403u );
			Write( p, 28, 2.0f );
			Write( p, 32, 1u );
			var wheel = Sdl.Translate( (nint)p );
			Assert.AreEqual( SdlEventKind.MouseWheel, wheel.Kind );
			Assert.AreEqual( -2.0f, wheel.DeltaY );

			// SDL_MouseButtonEvent: right button double click at (10, 20)
			raw.AsSpan().Clear();
			Write( p, 0, 0x401u );
			p[24] = 3;
			p[25] = 1;
			p[26] = 2;
			Write( p, 28, 10.0f );
			Write( p, 32, 20.0f );
			var button = Sdl.Translate( (nint)p );
			Assert.AreEqual( (SdlEventKind.MouseButtonDown, SdlMouseButton.Right, 2, 10.0f, 20.0f), (button.Kind, button.Button, button.Clicks, button.X, button.Y) );

			// SDL_TextInputEvent
			var text = Marshal.StringToCoTaskMemUTF8( "hé" );
			raw.AsSpan().Clear();
			Write( p, 0, 0x303u );
			Write( p, 24, text );
			Assert.AreEqual( "hé", Sdl.Translate( (nint)p ).Text );
			Marshal.FreeCoTaskMem( text );

			// Unmapped types keep SDL's number
			raw.AsSpan().Clear();
			Write( p, 0, 0x650u );
			var other = Sdl.Translate( (nint)p );
			Assert.AreEqual( (SdlEventKind.Other, 0x650u), (other.Kind, other.Type) );
		}
	}

	static unsafe void Write<T>( byte* p, int offset, T value ) where T : unmanaged => *(T*)(p + offset) = value;
}
