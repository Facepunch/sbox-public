using Borealis.Vulkan.Bindings;

namespace Borealis.Vulkan;

/// <summary>
/// How a swap chain's images hold colour (<see cref="SwapChain.ColorSpace"/>).
/// </summary>
public enum SwapChainColorSpace
{
	/// <summary>Standard range, sRGB-encoded.</summary>
	Srgb,

	/// <summary>HDR: linear with sRGB primaries, 1 being 80 nits and brighter values going above it (scRGB).</summary>
	ScRgb,

	/// <summary>HDR: Rec. 2020 primaries, encoded with the PQ curve (SMPTE ST 2084).</summary>
	Hdr10,
}

/// <summary>
/// A swap chain to create (<see cref="Device.CreateSwapChain"/>).
/// </summary>
public struct SwapChainInfo
{
	/// <summary>The window it presents to.</summary>
	public SurfaceSource Surface;

	/// <summary>The size to start at; the surface's own size wins where it has one.</summary>
	public int Width, Height;

	/// <summary>How presentation is paced.</summary>
	public PresentMode PresentMode;

	/// <summary>Images to ask for; 0 for 3.</summary>
	public int ImageCount;

	/// <summary>
	/// Prefer a linear (UNORM) format, for applications that encode sRGB themselves. Off by default: images are sRGB, so
	/// linear output is encoded on write.
	/// </summary>
	public bool Linear;

	/// <summary>
	/// Prefer an HDR format where the surface has one: scRGB, or HDR10 without it. <see cref="SwapChain.ColorSpace"/> says
	/// what was picked. Off by default.
	/// </summary>
	public bool Hdr;

	/// <summary>
	/// Let the driver switch the window to exclusive fullscreen when it covers its display, as NVIDIA's and AMD's Windows
	/// drivers do unless asked not to. Off by default, which keeps alt-tab and screen capture working.
	/// </summary>
	public bool AllowFullScreenExclusive;
}

/// <summary>
/// A window's chain of images to present (<see cref="Device.CreateSwapChain"/>). Each frame: <see cref="Acquire"/> an image,
/// draw into it (moving it from <see cref="ImageLayout.Undefined"/> to <see cref="ImageLayout.ColorTarget"/>, and to
/// <see cref="ImageLayout.Present"/> at the end), <see cref="Device.Submit"/> naming this swap chain, then
/// <see cref="Present"/>. Belongs to the thread that drives frames.
/// </summary>
public sealed unsafe class SwapChain : IDisposable
{
	readonly Device device;
	readonly VkDeviceApi vk;
	SwapChainInfo info;
	readonly ulong surface;

	ulong swapchain;
	TextureHandle[] images = [];
	ulong[] presentSemaphores = [];
	readonly List<AcquireSemaphore> acquireSemaphores = new();
	uint imageIndex;
	int acquireSlot = -1;

	// A semaphore an acquire signals: free again once the submission that waited for it is done (WaitedBy), or if no
	// acquire used it yet; Pending while an acquire signalled it and nothing waited for it yet
	sealed class AcquireSemaphore
	{
		public ulong Handle;
		public SyncPoint WaitedBy;
		public bool Pending;

		// Signalled with the semaphore, when the window system gives the image back (Armed until it's reset for another
		// acquire): what the hang watch reads to tell an image never given back from a GPU that stopped (DescribeAcquires).
		// Read there holding the slot's lock, which the frame thread holds to reset, replace or destroy it
		public ulong Fence;
		public bool Armed;
		public long AcquiredTicks;
		public uint Image;

		// Which acquire used it last, in order: the oldest is waited for at the cap (timeline values of different queues
		// aren't comparable)
		public long Acquire;
	}
	long acquires;
	bool outOfDate;
	bool disposed;

	/// <summary>The images' format.</summary>
	public Format Format { get; private set; }

	/// <summary>How the images hold colour. Can change whenever they're made again: the display's HDR may have been switched.</summary>
	public SwapChainColorSpace ColorSpace { get; private set; }

	/// <summary>The images' size.</summary>
	public int Width { get; private set; }

	/// <summary>The images' size.</summary>
	public int Height { get; private set; }

	/// <summary>The pacing in use, after falling back from what was asked for.</summary>
	public PresentMode PresentMode { get; private set; }

	/// <summary>How many images it has.</summary>
	public int ImageCount => images.Length;

	/// <summary>The image <see cref="Acquire"/> returned, until it's presented.</summary>
	public TextureHandle Current { get; private set; }

	internal bool HasImage => Current.IsValid;

	/// <summary>Zero when the image is acquired and one after its first accepted submission.</summary>
	internal int SubmitsForImage;

	/// <summary>Calls to <see cref="Present"/> that require a fallback clear because no work was submitted for the image.</summary>
	public int PresentsWithoutSubmit { get; private set; }

	/// <summary>Number of submissions that name the same acquired image again.</summary>
	public int RepeatedSubmits { get; internal set; }
	internal ulong AcquireSemaphoreHandle => acquireSemaphores[acquireSlot].Handle;

	/// <summary>For the tests: count submissions that finished as still running, so acquires reach the cap.</summary>
	internal bool BacklogForTests { get; set; }

	/// <summary>For the tests: run after an acquire waited for the oldest submission at the cap.</summary>
	internal Action CapWaitedForTests { get; set; }

	/// <summary>Acquire semaphores made so far, for the tests: one more each time every one was still in use, up to one per frame in flight and image.</summary>
	internal int AcquireSemaphoreCount => acquireSemaphores.Count;

	/// <summary>
	/// The submission naming this swap chain (<see cref="Device.Submit"/>) waits for the acquire's semaphore: it's free for
	/// another acquire once <paramref name="point"/> is done.
	/// </summary>
	internal void AcquireWaited( SyncPoint point )
	{
		var semaphore = acquireSemaphores[acquireSlot];
		semaphore.WaitedBy = point;
		semaphore.Pending = false;
	}

	// Drivers can return an image before its acquire semaphore signals. Cap outstanding semaphores by waiting for the oldest submission.
	int FreeAcquireSemaphore()
	{
		var oldest = -1;
		for ( int i = 0; i < acquireSemaphores.Count; i++ )
		{
			var semaphore = acquireSemaphores[i];
			if ( semaphore.Pending ) continue;
			if ( !semaphore.WaitedBy.IsValid || (!BacklogForTests && device.IsComplete( semaphore.WaitedBy )) ) return i;
			if ( oldest < 0 || semaphore.Acquire < acquireSemaphores[oldest].Acquire ) oldest = i;
		}

		if ( oldest >= 0 && acquireSemaphores.Count >= device.FramesInFlight + images.Length )
		{
			device.WaitFor( acquireSemaphores[oldest].WaitedBy, QueueWaitReason.Present );
			CapWaitedForTests?.Invoke();
			return oldest;
		}

		acquireSemaphores.Add( NewAcquireSemaphore() );
		return acquireSemaphores.Count - 1;
	}
	internal ulong PresentSemaphore => presentSemaphores[imageIndex];

	internal SwapChain( Device device, in SwapChainInfo info )
	{
		if ( !device.Presentation ) throw new GpuException( "This device was made without presentation (DeviceOptions.Presentation)" );

		this.device = device;
		this.info = info;
		vk = device.Vk;
		surface = info.Surface.CreateSurface( device.Instance );

		try
		{
			var queue = device.QueueFor( QueueType.Graphics );
			uint supported;
			device.Instance.vkGetPhysicalDeviceSurfaceSupportKHR( device.PhysicalDevice, queue.Family, surface, &supported ).Check( "vkGetPhysicalDeviceSurfaceSupportKHR" );
			if ( supported == 0 ) throw new GpuException( "The graphics queue can't present to this window" );

			for ( int i = 0; i < device.FramesInFlight; i++ ) acquireSemaphores.Add( NewAcquireSemaphore() );

			Create( info.Width, info.Height );
		}
		catch
		{
			// Release partially created resources so presentation can be retried.
			foreach ( var semaphore in acquireSemaphores ) DestroyAcquireSemaphore( semaphore );
			acquireSemaphores.Clear();
			device.Instance.vkDestroySurfaceKHR( device.Instance.Instance, surface, null );
			throw;
		}

		device.Register( this );
	}

	AcquireSemaphore NewAcquireSemaphore() => new() { Handle = CreateSemaphore(), Fence = CreateFence() };

	ulong CreateFence()
	{
		var create = new VkFenceCreateInfo { sType = VkStructureType.FenceCreateInfo };
		ulong fence;
		vk.vkCreateFence( vk.Device, &create, null, &fence ).Check( "vkCreateFence" );
		return fence;
	}

	void DestroyAcquireSemaphore( AcquireSemaphore semaphore )
	{
		lock ( semaphore )
		{
			vk.vkDestroySemaphore( vk.Device, semaphore.Handle, null );
			vk.vkDestroyFence( vk.Device, semaphore.Fence, null );
			semaphore.Fence = 0;
			semaphore.Armed = false;
		}
	}

	ulong CreateSemaphore()
	{
		var create = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo };
		ulong semaphore;
		vk.vkCreateSemaphore( vk.Device, &create, null, &semaphore ).Check( "vkCreateSemaphore" );
		return semaphore;
	}

	void Create( int width, int height )
	{
		var instance = device.Instance;
		VkSurfaceCapabilitiesKHR caps;
		instance.vkGetPhysicalDeviceSurfaceCapabilitiesKHR( device.PhysicalDevice, surface, &caps ).Check( "vkGetPhysicalDeviceSurfaceCapabilitiesKHR" );

		// A surface with a size of its own (Win32, X11) dictates it; Wayland leaves it to us
		uint w, h;
		if ( caps.currentExtent.width != uint.MaxValue )
		{
			w = caps.currentExtent.width;
			h = caps.currentExtent.height;
		}
		else
		{
			w = (uint)Math.Clamp( width, (int)caps.minImageExtent.width, (int)caps.maxImageExtent.width );
			h = (uint)Math.Clamp( height, (int)caps.minImageExtent.height, (int)caps.maxImageExtent.height );
		}

		Width = (int)w;
		Height = (int)h;
		if ( w == 0 || h == 0 ) return; // Minimised: nothing to make until it's restored

		uint formatCount;
		instance.vkGetPhysicalDeviceSurfaceFormatsKHR( device.PhysicalDevice, surface, &formatCount, null ).Check( "vkGetPhysicalDeviceSurfaceFormatsKHR" );
		var formats = stackalloc VkSurfaceFormatKHR[(int)formatCount];
		instance.vkGetPhysicalDeviceSurfaceFormatsKHR( device.PhysicalDevice, surface, &formatCount, formats ).Check( "vkGetPhysicalDeviceSurfaceFormatsKHR" );

		var (chosen, colorSpace) = ChooseFormat( new ReadOnlySpan<VkSurfaceFormatKHR>( formats, (int)formatCount ), info.Linear, info.Hdr );

		uint modeCount;
		instance.vkGetPhysicalDeviceSurfacePresentModesKHR( device.PhysicalDevice, surface, &modeCount, null ).Check( "vkGetPhysicalDeviceSurfacePresentModesKHR" );
		var modes = stackalloc VkPresentMode[(int)modeCount];
		instance.vkGetPhysicalDeviceSurfacePresentModesKHR( device.PhysicalDevice, surface, &modeCount, modes ).Check( "vkGetPhysicalDeviceSurfacePresentModesKHR" );

		var modeTotal = (int)modeCount;
		bool Has( VkPresentMode mode )
		{
			for ( int i = 0; i < modeTotal; i++ )
			{
				if ( modes[i] == mode ) return true;
			}

			return false;
		}

		var presentMode = VkPresentMode.Fifo;
		PresentMode = PresentMode.Fifo;
		if ( info.PresentMode == PresentMode.FifoLatestReady && device.FifoLatestReady && Has( VkPresentMode.FifoLatestReady ) ) (presentMode, PresentMode) = (VkPresentMode.FifoLatestReady, PresentMode.FifoLatestReady);
		else if ( info.PresentMode == PresentMode.FifoLatestReady && !Has( VkPresentMode.Mailbox ) && Has( VkPresentMode.Immediate ) ) (presentMode, PresentMode) = (VkPresentMode.Immediate, PresentMode.Immediate);
		else if ( info.PresentMode == PresentMode.Immediate && Has( VkPresentMode.Immediate ) ) (presentMode, PresentMode) = (VkPresentMode.Immediate, PresentMode.Immediate);
		else if ( info.PresentMode != PresentMode.Fifo && Has( VkPresentMode.Mailbox ) ) (presentMode, PresentMode) = (VkPresentMode.Mailbox, PresentMode.Mailbox);

		var count = (uint)(info.ImageCount > 0 ? info.ImageCount : 3);
		count = Math.Max( count, caps.minImageCount );
		if ( caps.maxImageCount != 0 ) count = Math.Min( count, caps.maxImageCount );

		var usage = Bindings.Vk.ImageColorAttachment | (caps.supportedUsageFlags & (Bindings.Vk.ImageTransferDst | Bindings.Vk.ImageTransferSrc));
		var old = swapchain;
		var exclusive = new VkSurfaceFullScreenExclusiveInfoEXT { sType = VkStructureType.SurfaceFullScreenExclusiveInfoExt, fullScreenExclusive = Bindings.Vk.FullScreenExclusiveDisallowed };
		var create = new VkSwapchainCreateInfoKHR
		{
			sType = VkStructureType.SwapchainCreateInfoKhr,
			pNext = device.CanDisallowFullScreenExclusive && !info.AllowFullScreenExclusive ? &exclusive : null,
			surface = surface,
			minImageCount = count,
			imageFormat = chosen.format,
			imageColorSpace = chosen.colorSpace,
			imageExtent = new VkExtent2D { width = w, height = h },
			imageArrayLayers = 1,
			imageUsage = usage,
			preTransform = (caps.supportedTransforms & Bindings.Vk.TransformIdentity) != 0 ? Bindings.Vk.TransformIdentity : caps.currentTransform,
			compositeAlpha = (caps.supportedCompositeAlpha & Bindings.Vk.CompositeAlphaOpaque) != 0 ? Bindings.Vk.CompositeAlphaOpaque : caps.supportedCompositeAlpha & (uint)-(int)caps.supportedCompositeAlpha,
			presentMode = presentMode,
			clipped = 1,
			oldSwapchain = old,
		};

		ulong created;
		VkResult result;
		using ( device.InCall( "vkCreateSwapchainKHR"u8 ) ) result = vk.vkCreateSwapchainKHR( vk.Device, &create, null, &created );
		swapchain = 0;
		if ( old != 0 ) vk.vkDestroySwapchainKHR( vk.Device, old, null );
		device.Check( result, "vkCreateSwapchainKHR" );
		swapchain = created;
		ColorSpace = colorSpace;

		// For device-loss reports: a remade chain starts its images again from the first
		device.RememberEvent( "swap chain made, width:", w );

		try
		{
			TakeImages( w, h, chosen.format );
		}
		catch
		{
			// Undone in reverse, the chain last: there's none until the next acquire or resize makes one again
			for ( int i = images.Length - 1; i >= 0; i-- )
			{
				if ( presentSemaphores[i] != 0 ) vk.vkDestroySemaphore( vk.Device, presentSemaphores[i], null );
				if ( images[i].IsValid ) device.RemoveExternalTexture( images[i] );
			}

			images = [];
			presentSemaphores = [];
			vk.vkDestroySwapchainKHR( vk.Device, swapchain, null );
			swapchain = 0;
			throw;
		}

		outOfDate = false;
	}

	/// <summary>
	/// The surface format to present in: with <paramref name="hdr"/> scRGB, then HDR10, when the surface has them; otherwise
	/// 8-bit sRGB, or failing that the first format that isn't an HDR one.
	/// </summary>
	internal static (VkSurfaceFormatKHR Format, SwapChainColorSpace ColorSpace) ChooseFormat( ReadOnlySpan<VkSurfaceFormatKHR> formats, bool linear, bool hdr )
	{
		static bool Find( ReadOnlySpan<VkSurfaceFormatKHR> formats, VkFormat format, int colorSpace, out VkSurfaceFormatKHR found )
		{
			foreach ( var candidate in formats )
			{
				if ( candidate.format != format || candidate.colorSpace != colorSpace ) continue;
				found = candidate;
				return true;
			}

			found = default;
			return false;
		}

		VkSurfaceFormatKHR match;
		if ( hdr )
		{
			if ( Find( formats, VkFormat.R16G16B16A16Sfloat, Bindings.Vk.ColorSpaceExtendedSrgbLinear, out match ) ) return (match, SwapChainColorSpace.ScRgb);
			if ( Find( formats, VkFormat.A2B10G10R10UnormPack32, Bindings.Vk.ColorSpaceHdr10St2084, out match ) ) return (match, SwapChainColorSpace.Hdr10);
			if ( Find( formats, VkFormat.A2R10G10B10UnormPack32, Bindings.Vk.ColorSpaceHdr10St2084, out match ) ) return (match, SwapChainColorSpace.Hdr10);
		}

		ReadOnlySpan<VkFormat> preferred = linear ? [VkFormat.B8G8R8A8Unorm, VkFormat.R8G8B8A8Unorm] : [VkFormat.B8G8R8A8Srgb, VkFormat.R8G8B8A8Srgb];
		foreach ( var want in preferred )
		{
			if ( Find( formats, want, Bindings.Vk.ColorSpaceSrgbNonlinear, out match ) ) return (match, SwapChainColorSpace.Srgb);
		}

		foreach ( var candidate in formats )
		{
			if ( candidate.colorSpace == Bindings.Vk.ColorSpaceSrgbNonlinear ) return (candidate, SwapChainColorSpace.Srgb);
		}

		return (formats[0], SwapChainColorSpace.Srgb);
	}

	/// <summary>Called once each swap chain image is registered with the device, by index: for the tests to make one fail.</summary>
	internal static Action<int> ImageTakenForTests { get; set; }

	/// <summary>The new chain's images, each registered with the device as a texture, and a present semaphore for each.</summary>
	void TakeImages( uint w, uint h, VkFormat format )
	{
		images = [];
		presentSemaphores = [];
		uint imageCount;
		vk.vkGetSwapchainImagesKHR( vk.Device, swapchain, &imageCount, null ).Check( "vkGetSwapchainImagesKHR" );
		var vkImages = stackalloc ulong[(int)imageCount];
		vk.vkGetSwapchainImagesKHR( vk.Device, swapchain, &imageCount, vkImages ).Check( "vkGetSwapchainImagesKHR" );

		Format = Formats.FromVk( format );
		var textureInfo = new TextureInfo
		{
			Width = (int)w,
			Height = (int)h,
			Depth = 1,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Format = Format,
			Usage = TextureUsage.ColorTarget | TextureUsage.CopyDestination,
			Name = "Swap chain",
		};

		images = new TextureHandle[imageCount];
		presentSemaphores = new ulong[imageCount];
		for ( int i = 0; i < imageCount; i++ )
		{
			images[i] = device.AddExternalTexture( vkImages[i], textureInfo, format );
			presentSemaphores[i] = CreateSemaphore();
			device.SetName( VkObjectType.Image, vkImages[i], $"Swap chain image {i}" );
			ImageTakenForTests?.Invoke( i );
		}
	}

	void Release()
	{
		// An image acquired and never submitted for leaves its semaphore signalled, which no acquire may use again: it's
		// made anew (the GPU is idle here)
		if ( Current.IsValid && acquireSlot >= 0 && acquireSemaphores[acquireSlot] is { Pending: true } signalled )
		{
			lock ( signalled )
			{
				DestroyAcquireSemaphore( signalled );
				signalled.Handle = CreateSemaphore();
				signalled.Fence = CreateFence();
				signalled.Armed = false;
				signalled.Pending = false;
				signalled.WaitedBy = default;
			}
		}

		foreach ( var image in images ) device.RemoveExternalTexture( image );
		foreach ( var semaphore in presentSemaphores ) vk.vkDestroySemaphore( vk.Device, semaphore, null );
		images = [];
		presentSemaphores = [];
		Current = default;
	}

	/// <summary>
	/// The images may still be in use on a device taken as lost on a host timeout (<see cref="Device.IsHung"/>): waiting for
	/// the GPU returns at once there, so nothing that would free them may run.
	/// </summary>
	void ThrowIfHung( string call )
	{
		if ( device.IsHung ) throw new GpuException( call, VkResult.ErrorDeviceLost );
	}

	/// <summary>
	/// Make the images a new size: after the window resizes. Waits for the GPU.
	/// </summary>
	public void Resize( int width, int height )
	{
		ThrowIfHung( "Resize" );
		FinishPresent();
		device.WaitIdle();

		// The wait itself can time out and take the device as lost
		ThrowIfHung( "Resize" );
		Release();
		Create( width, height );
	}

	/// <summary>
	/// Pace presentation differently from now on (vsync switched): makes the images again with the new mode. Waits for the
	/// GPU. Not while an image is acquired.
	/// </summary>
	public void SetPresentMode( PresentMode mode )
	{
		if ( Current.IsValid ) throw new InvalidOperationException( "An image is acquired" );
		if ( info.PresentMode == mode ) return;
		info.PresentMode = mode;
		Resize( Width, Height );
	}

	/// <summary>
	/// Present in HDR from now on, or stop: makes the images again. <see cref="ColorSpace"/> says whether the surface could.
	/// Waits for the GPU. Not while an image is acquired.
	/// </summary>
	public void SetHdr( bool hdr )
	{
		if ( Current.IsValid ) throw new InvalidOperationException( "An image is acquired" );
		if ( info.Hdr == hdr ) return;
		info.Hdr = hdr;
		Resize( Width, Height );
	}

	/// <summary>
	/// Take the next image to draw into. Returns false, with no image, while the window is minimised. Recreates the
	/// images first if the window changed size.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;
		if ( Current.IsValid ) throw new InvalidOperationException( "The last acquired image wasn't presented" );

		// The swap chain is the present thread's until the last present is queued
		FinishPresent();

		for ( int attempt = 0; attempt < 2; attempt++ )
		{
			if ( outOfDate || swapchain == 0 || images.Length == 0 ) Resize( Width, Height );
			if ( images.Length == 0 ) return false;

			device.ThrowIfLost( "vkAcquireNextImageKHR" );
			acquireSlot = FreeAcquireSemaphore();

			// The wait for the oldest submission at the cap can time out and take the device as lost: no waiting on its
			// image's fence, or resetting it, after that
			device.ThrowIfLost( "vkAcquireNextImageKHR" );
			var slot = acquireSemaphores[acquireSlot];
			if ( slot.Armed )
			{
				// Signalled already (what waited for its semaphore is done): seen so before it's reset
				WaitForImage( slot );
				lock ( slot )
				{
					var fence = slot.Fence;
					device.Check( vk.vkResetFences( vk.Device, 1, &fence ), "vkResetFences" );
					slot.Armed = false;
				}
			}

			uint index;
			var result = AcquireNext( &index );

			if ( result == VkResult.ErrorOutOfDate )
			{
				outOfDate = true;
				continue;
			}

			if ( result == VkResult.Suboptimal ) outOfDate = true;
			else device.Check( result, "vkAcquireNextImageKHR" );

			lock ( slot )
			{
				slot.Pending = true;
				slot.Armed = true;
				slot.Image = index;
				slot.AcquiredTicks = System.Diagnostics.Stopwatch.GetTimestamp();
				slot.Acquire = ++acquires;
			}
			imageIndex = index;
			Current = image = images[index];
			SubmitsForImage = 0;
			device.RememberEvent( "acquired image, slot*16+image:", acquireSlot * 16 + index );
			return true;
		}

		return false;
	}

	/// <summary>
	/// Queue the acquired image for presentation after its submission finishes. If nothing was submitted, present a clear image.
	/// </summary>
	public void Present()
	{
		if ( !Current.IsValid ) throw new InvalidOperationException( "No image was acquired" );

		// Nothing was submitted for the image: consume the acquire semaphore and signal the present semaphore by clearing it.
		if ( SubmitsForImage == 0 && !device.IsLost )
		{
			PresentsWithoutSubmit++;
			device.RememberEvent( "present without a submission for the image:", (int)imageIndex );
			device.Warn( "Borealis.Vulkan.PresentWithoutSubmit", "A swap chain image was presented with nothing submitted for it since it was acquired; it was cleared before presentation" + (PresentsWithoutSubmit == 1 ? " (first time, from:\n" + Environment.StackTrace + ")" : "") );
			var list = device.BeginCommandList( QueueType.Graphics, "Present without a frame" );
			try
			{
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
				list.BeginRendering( [ColorTarget.Of( Current, new System.Numerics.Vector4( 0, 0, 0, 1 ) )] );
				list.EndRendering();
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.ColorTarget, ImageLayout.Present, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
			}
			catch
			{
				list.Discard();
				throw;
			}
			device.Submit( list, default, this );
		}

		// The submission the present waits for: the frame's own, or the empty one above
		var drawn = acquireSemaphores[acquireSlot].WaitedBy;
		if ( PresentOnThread )
		{
			PresentLater( imageIndex, drawn );
			Current = default;
			return;
		}

		PresentNow( imageIndex, drawn );
		Current = default;
	}

	/// <summary>
	/// Queue the presents on a thread of their own (<see cref="Present"/> hands the image over and returns): the present
	/// call's own cost leaves the thread driving frames. The next <see cref="Acquire"/>, a resize and disposing wait for the
	/// last present to be queued, and an error it met (a lost device) is thrown there.
	/// </summary>
	public bool PresentOnThread { get; set; }

	System.Threading.Thread presentThread;

	/// <summary>Whether the present thread still has a request to queue. <see cref="Acquire"/> waits for it.</summary>
	public bool Presenting
	{
		get
		{
			if ( presentThread is null ) return false;
			lock ( presentGate ) return presentWaiting >= 0;
		}
	}

	/// <summary>Whether the present thread is running, for the tests.</summary>
	internal bool PresentThreadRunning => presentThread is { IsAlive: true };

	readonly object presentGate = new();
	int presentWaiting = -1;
	SyncPoint presentDrawn;
	bool presentStopping;
	Exception presentError;

	void PresentLater( uint index, SyncPoint drawn )
	{
		lock ( presentGate )
		{
			while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
			presentWaiting = (int)index;
			presentDrawn = drawn;
			System.Threading.Monitor.PulseAll( presentGate );
		}

		if ( presentThread is null )
		{
			presentThread = new System.Threading.Thread( PresentLoop ) { IsBackground = true, Name = "Borealis.Vulkan present", Priority = System.Threading.ThreadPriority.AboveNormal };
			presentThread.Start();
		}
	}

	void PresentLoop()
	{
		while ( true )
		{
			int index;
			SyncPoint drawn;
			lock ( presentGate )
			{
				while ( presentWaiting < 0 && !presentStopping ) System.Threading.Monitor.Wait( presentGate );
				if ( presentWaiting < 0 ) return;
				index = presentWaiting;
				drawn = presentDrawn;
			}

			Exception failed = null;
			try
			{
				PresentNow( (uint)index, drawn );
			}
			catch ( Exception e )
			{
				failed = e;
			}

			lock ( presentGate )
			{
				// The first failure is the one thrown: a later one is most often what the first left behind
				presentError ??= failed;
				presentWaiting = -1;
				System.Threading.Monitor.PulseAll( presentGate );
			}
		}
	}

	/// <summary>Wait until the last present handed to the present thread is queued; throw what it met.</summary>
	void FinishPresent()
	{
		if ( presentThread is null ) return;
		Exception error;
		lock ( presentGate )
		{
			while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
			error = presentError;
			presentError = null;
		}

		if ( error is not null ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( error );
	}

	/// <summary>
	/// Wait on the submission before presenting when the driver repeatedly busy-waits for drawing to finish, as with Xvfb.
	/// Skip the wait periodically to detect changes in presentation behaviour.
	/// </summary>
	internal bool PresentWaitsForGpu { get; private set; }

	internal const int PresentWaitsAfter = 8;
	internal const int PresentWaitProbe = 256;
	const long PresentWaitMinTicks = System.TimeSpan.TicksPerMillisecond / 4;
	int presentWaitStreak;
	int presentsSinceProbe;

	void PresentNow( uint imageIndex, SyncPoint drawn )
	{
		// On Wayland, explicit sync (linux-drm-syncobj-v1) forbids an intervening wl_surface.commit between
		// set_acquire_point and set_release_point; wait on the submission so the WSI emits them atomically.
		var wayland = info.Surface.Type == SurfaceSource.Kind.Wayland;
		var waitFirst = wayland ? drawn.IsValid : PresentWaitsForGpu && drawn.IsValid && ++presentsSinceProbe < PresentWaitProbe;
		if ( !wayland && !waitFirst ) presentsSinceProbe = 0;
		if ( waitFirst ) device.WaitFor( drawn, QueueWaitReason.Present );
		var drawnBefore = !drawn.IsValid || waitFirst || device.IsComplete( drawn );

		var semaphore = presentSemaphores[imageIndex];
		var chain = swapchain;
		var index = imageIndex;
		var present = new VkPresentInfoKHR
		{
			sType = VkStructureType.PresentInfoKhr,
			waitSemaphoreCount = 1,
			pWaitSemaphores = &semaphore,
			swapchainCount = 1,
			pSwapchains = &chain,
			pImageIndices = &index,
		};

		var queue = device.QueueFor( QueueType.Graphics );
		VkResult result;
		using ( device.Enter( "vkQueuePresentKHR" ) )
		{
			var presentStart = System.Diagnostics.Stopwatch.GetTimestamp();
			using ( device.InCall( "vkQueuePresentKHR"u8 ) ) lock ( queue.HandleLock ) result = vk.vkQueuePresentKHR( queue.Handle, &present );
			var presentEnd = System.Diagnostics.Stopwatch.GetTimestamp();
			if ( Memory.AllocationTrace.Enabled ) Memory.AllocationTrace.Note( false, 0, -1, Memory.AllocationTrace.Present, 0, presentStart, presentEnd - presentStart );

			if ( !drawnBefore ) NotePresentWait( device.IsComplete( drawn ) && System.Diagnostics.Stopwatch.GetElapsedTime( presentStart, presentEnd ).Ticks >= PresentWaitMinTicks );
		}

		device.RememberEvent( "presented image, result*16+image:", (int)result * 16 + index );
		if ( result is VkResult.ErrorOutOfDate or VkResult.Suboptimal ) outOfDate = true;
		else device.Check( result, "vkQueuePresentKHR", queue.Type );
	}

	void NotePresentWait( bool waited )
	{
		presentWaitStreak = waited ? presentWaitStreak + 1 : 0;
		var waits = presentWaitStreak >= PresentWaitsAfter || (PresentWaitsForGpu && waited);
		if ( waits == PresentWaitsForGpu ) return;
		PresentWaitsForGpu = waits;
		device.RememberEvent( "present waits for the GPU first:", waits ? 1 : 0 );
	}

	/// <summary>
	/// <c>vkAcquireNextImageKHR</c> in slices rather than with no timeout: an image that never comes back (the GPU stopped)
	/// takes the device as lost after <see cref="Device.HangSeconds"/> instead of holding the thread forever.
	/// </summary>
	VkResult AcquireNext( uint* index )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		using var _ = device.Enter( "vkAcquireNextImageKHR" );
		while ( true )
		{
			VkResult result;
			using ( device.InCall( "vkAcquireNextImageKHR"u8 ) ) result = vk.vkAcquireNextImageKHR( vk.Device, swapchain, 500_000_000, acquireSemaphores[acquireSlot].Handle, acquireSemaphores[acquireSlot].Fence, index );
			if ( result is not (VkResult.Timeout or VkResult.NotReady) ) return result;

			var waited = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= device.HangSeconds )
			{
				device.MarkLost( $"No swap chain image came back in {waited:F0} s", call: "host_timeout", result: $"no image in {waited:F0} s (vkAcquireNextImageKHR)" );
				return VkResult.ErrorDeviceLost;
			}
		}
	}

	/// <summary>
	/// Wait on the CPU for the window system to release an acquired image before submitting work for it.
	/// Windows can return an image from acquire while still holding it. Enable with <c>BOREALIS_ACQUIRE_WAIT=1</c>.
	/// </summary>
	public bool WaitsForImages { get; set; } = WaitsForImagesDefault;

	/// <summary>The default of <see cref="WaitsForImages"/>.</summary>
	public static bool WaitsForImagesDefault { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_ACQUIRE_WAIT" ) == "1";

	/// <summary>Wait on the CPU until the acquired image is given back (<see cref="WaitsForImages"/>).</summary>
	internal void WaitForAcquired()
	{
		if ( Current.IsValid && acquireSlot >= 0 && acquireSemaphores[acquireSlot] is { Armed: true } slot ) WaitForImage( slot );
	}

	/// <summary>
	/// Wait in slices for an acquired image's fence: taken as lost after <see cref="Device.HangSeconds"/>, as an image that
	/// never comes back.
	/// </summary>
	void WaitForImage( AcquireSemaphore slot )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var fence = slot.Fence;
		using var _ = device.Enter( "waiting for an acquired image" );
		while ( true )
		{
			var result = vk.vkWaitForFences( vk.Device, 1, &fence, 1, 100_000_000 );
			if ( result == VkResult.Success ) return;
			if ( result != VkResult.Timeout )
			{
				device.Check( result, "vkWaitForFences" );
				return;
			}

			var waited = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= device.HangSeconds )
			{
				device.MarkLost( $"An acquired swap chain image wasn't given back in {waited:F0} s", call: "host_timeout", result: $"no image given back in {waited:F0} s (vkWaitForFences)" );
				return;
			}
		}
	}

	/// <summary>
	/// For the hang watch: each acquired image the GPU hasn't finished waiting for, and whether the window system has given
	/// it back (its fence). Read from another thread; a list changing meanwhile gives up quietly, and a slot the frame thread
	/// holds (resetting, replacing or destroying its fence) is skipped rather than waited for.
	/// </summary>
	internal string DescribeAcquires()
	{
		try
		{
			var text = new System.Text.StringBuilder();
			foreach ( var slot in acquireSemaphores.ToArray() )
			{
				if ( slot is null || !System.Threading.Monitor.TryEnter( slot ) ) continue;
				try
				{
					if ( !slot.Armed || (!slot.Pending && (!slot.WaitedBy.IsValid || device.IsComplete( slot.WaitedBy ))) ) continue;
					var status = vk.vkGetFenceStatus( vk.Device, slot.Fence );
					var given = status == VkResult.Success ? "given back" : status == VkResult.NotReady ? "NOT given back" : status.ToString();
					var waiting = slot.Pending ? "not submitted for yet" : $"waited for by {slot.WaitedBy.Queue} {slot.WaitedBy.Value}";
					text.Append( $"; image {slot.Image} acquired {System.Diagnostics.Stopwatch.GetElapsedTime( slot.AcquiredTicks ).TotalMilliseconds:F0} ms ago, {given}, {waiting}" );
				}
				finally
				{
					System.Threading.Monitor.Exit( slot );
				}
			}

			return text.ToString();
		}
		catch ( Exception e ) when ( e is ArgumentException or InvalidOperationException )
		{
			return "";
		}
	}

	/// <summary>
	/// Wait for the GPU and destroy the swap chain and its surface. On a device taken as lost on a host timeout
	/// (<see cref="Device.IsHung"/>), before or in the wait, submitted work may still use them: they're destroyed by the
	/// device's teardown once the GPU is seen to finish.
	/// </summary>
	public void Dispose() => Dispose( gpuDone: false );

	// Whether its native objects are destroyed: a dispose on a hung device leaves them to the device's teardown
	bool released;

	/// <summary><see cref="Dispose()"/>; from the device's teardown, <paramref name="gpuDone"/>: the GPU has finished with it.</summary>
	internal void Dispose( bool gpuDone )
	{
		if ( released ) return;
		if ( !disposed )
		{
			disposed = true;

			// Let the last present reach the queue before stopping the thread.
			if ( presentThread is not null )
			{
				lock ( presentGate )
				{
					while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
					presentStopping = true;
					System.Threading.Monitor.PulseAll( presentGate );
				}

				presentThread.Join();
				presentThread = null;
			}

			device.WaitIdle();
		}

		if ( device.IsHung && !gpuDone ) return;
		released = true;
		Release();
		foreach ( var semaphore in acquireSemaphores ) DestroyAcquireSemaphore( semaphore );
		if ( swapchain != 0 ) vk.vkDestroySwapchainKHR( vk.Device, swapchain, null );
		device.Instance.vkDestroySurfaceKHR( device.Instance.Instance, surface, null );
		device.Unregister( this );
	}
}

public sealed partial class Device
{
	/// <summary>
	/// Create a swap chain for a window. The device must have been made with <see cref="DeviceOptions.Presentation"/>.
	/// </summary>
	public SwapChain CreateSwapChain( in SwapChainInfo info ) => new( this, info );
}
