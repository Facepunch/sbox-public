using Borealis.Vulkan;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// One eye's swap chain: images the runtime owns and shows, each added to Borealis.Vulkan's device as an external texture
/// the eye's frame is copied into. A depth swap chain takes the eye's depth, for the compositor's reprojection.
/// </summary>
internal sealed unsafe class XrSwapchain : IDisposable
{
	// VkFormat values: sRGB 8-bit colour, so the compositor decodes the gamma-encoded pixels the engine writes
	const long VkFormatR8G8B8A8Srgb = 43;
	const long VkFormatB8G8R8A8Srgb = 50;

	// 32-bit float depth, as Borealis draws it, so the eye's depth is copied in as it is
	const long VkFormatD32Sfloat = 126;

	readonly XrInstanceApi api;
	readonly Device device;

	public ulong Handle { get; private set; }
	public Vector2Int Size { get; }

	/// <summary>The engine format the eye renders in, with the swap chain's channel order, so the copy is bit for bit.</summary>
	public ImageFormat EyeFormat { get; }

	public bool IsDepth { get; }

	TextureHandle[] images = [];

	/// <summary>The image acquired and waited for this frame, or -1.</summary>
	int acquired = -1;

	public XrSwapchain( XrInstanceApi api, ulong session, Device device, Vector2Int size, string name, bool depth = false )
	{
		this.api = api;
		this.device = device;
		Size = size;
		IsDepth = depth;

		var format = ChooseFormat( session, depth );
		EyeFormat = depth ? ImageFormat.D32 : format == VkFormatB8G8R8A8Srgb ? ImageFormat.BGRA8888 : ImageFormat.RGBA8888;

		var info = new XrSwapchainCreateInfo
		{
			type = XrStructureType.SwapchainCreateInfo,
			usageFlags = depth
				? XrConst.SwapchainUsageDepthStencilAttachment | XrConst.SwapchainUsageTransferDst
				: XrConst.SwapchainUsageColorAttachment | XrConst.SwapchainUsageTransferDst | XrConst.SwapchainUsageSampled,
			format = format,
			sampleCount = 1,
			width = (uint)size.x,
			height = (uint)size.y,
			faceCount = 1,
			arraySize = 1,
			mipCount = 1,
		};

		ulong swapchain = 0;
		var result = api.xrCreateSwapchain( session, &info, &swapchain );
		if ( !result.Succeeded() ) throw new XrException( "xrCreateSwapchain", result );
		Handle = swapchain;

		try
		{
			uint count = 0;
			result = api.xrEnumerateSwapchainImages( Handle, 0, &count, null );
			if ( !result.Succeeded() ) throw new XrException( "xrEnumerateSwapchainImages", result );

			var vkImages = new XrSwapchainImageVulkanKHR[count];
			for ( var i = 0; i < count; i++ ) vkImages[i].type = XrStructureType.SwapchainImageVulkanKHR;
			fixed ( XrSwapchainImageVulkanKHR* p = vkImages )
			{
				result = api.xrEnumerateSwapchainImages( Handle, count, &count, p );
				if ( !result.Succeeded() ) throw new XrException( "xrEnumerateSwapchainImages", result );
			}

			var textureFormat = depth ? Format.D32Float : format == VkFormatB8G8R8A8Srgb ? Format.BGRA8Srgb : Format.RGBA8Srgb;
			var textureInfo = TextureInfo.Texture2D( size.x, size.y, textureFormat, name: name );
			textureInfo.Usage = depth ? TextureUsage.DepthTarget | TextureUsage.CopyDestination : TextureUsage.ColorTarget | TextureUsage.CopyDestination | TextureUsage.Sampled;

			images = new TextureHandle[count];
			for ( var i = 0; i < count; i++ ) images[i] = device.AddExternalImage( vkImages[i].image, textureInfo );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	long ChooseFormat( ulong session, bool depth )
	{
		uint count = 0;
		var result = api.xrEnumerateSwapchainFormats( session, 0, &count, null );
		if ( !result.Succeeded() ) throw new XrException( "xrEnumerateSwapchainFormats", result );

		var formats = stackalloc long[(int)count];
		result = api.xrEnumerateSwapchainFormats( session, count, &count, formats );
		if ( !result.Succeeded() ) throw new XrException( "xrEnumerateSwapchainFormats", result );

		// The runtime lists what it prefers first
		for ( var i = 0; i < count; i++ )
		{
			if ( depth ? formats[i] == VkFormatD32Sfloat : formats[i] is VkFormatR8G8B8A8Srgb or VkFormatB8G8R8A8Srgb ) return formats[i];
		}

		if ( depth ) throw new XrException( "xrEnumerateSwapchainFormats (no 32-bit float depth format)", XrResult.ErrorSwapchainFormatUnsupported );
		throw new XrException( "xrEnumerateSwapchainFormats (no 8-bit sRGB colour format)", XrResult.ErrorSwapchainFormatUnsupported );
	}

	/// <summary>
	/// Acquire the next image and wait until the runtime is done reading it. Runs on the render thread with the graphics
	/// queue held: the runtime may use it.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;

		var acquireInfo = new XrSwapchainImageAcquireInfo { type = XrStructureType.SwapchainImageAcquireInfo };
		uint index = 0;
		var result = api.xrAcquireSwapchainImage( Handle, &acquireInfo, &index );
		if ( !result.Succeeded() )
		{
			VRSystem.ReportFailure( "xrAcquireSwapchainImage", result );
			return false;
		}

		var waitInfo = new XrSwapchainImageWaitInfo { type = XrStructureType.SwapchainImageWaitInfo, timeout = XrConst.InfiniteDuration };
		result = api.xrWaitSwapchainImage( Handle, &waitInfo );
		acquired = (int)index;
		if ( !result.Succeeded() )
		{
			VRSystem.ReportFailure( "xrWaitSwapchainImage", result );
			Release();
			return false;
		}

		image = images[index];
		return true;
	}

	/// <summary>Give the acquired image back, once what writes it has been submitted.</summary>
	public void Release()
	{
		if ( acquired < 0 ) return;
		acquired = -1;

		var info = new XrSwapchainImageReleaseInfo { type = XrStructureType.SwapchainImageReleaseInfo };
		var result = api.xrReleaseSwapchainImage( Handle, &info );
		if ( !result.Succeeded() ) VRSystem.ReportFailure( "xrReleaseSwapchainImage", result );
	}

	/// <summary>The whole image, as a projection layer's view takes it.</summary>
	public XrSwapchainSubImage SubImage => new()
	{
		swapchain = Handle,
		imageRect = new XrRect2Di { extent = new XrExtent2Di { width = Size.x, height = Size.y } },
	};

	/// <summary>Let the images and the swap chain go. The caller makes sure the GPU is done with them.</summary>
	public void Dispose()
	{
		foreach ( var image in images ) device.RemoveExternalImage( image );
		images = [];

		if ( Handle != 0 ) api.xrDestroySwapchain( Handle );
		Handle = 0;
	}
}
