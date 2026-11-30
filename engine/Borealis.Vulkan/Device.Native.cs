namespace Borealis.Vulkan;

/// <summary>
/// Vulkan handles and graphics queue family for external libraries. Use <c>vkGetInstanceProcAddr</c> to load
/// additional entry points.
/// </summary>
public readonly record struct NativeDevice( nint Instance, nint PhysicalDevice, nint Device, nint GetInstanceProcAddr, uint GraphicsFamily );

/// <summary>
/// A texture's Vulkan image, its default view (every mip and layer; depth alone for a depth format) and its <c>VkFormat</c>.
/// </summary>
public readonly record struct NativeTexture( ulong Image, ulong View, int Format, int Width, int Height );

public sealed unsafe partial class Device
{
	/// <summary>
	/// Vulkan handles for recording external work through <see cref="CommandList.BeginNative"/>. The caller must
	/// transition textures to the layouts that work expects.
	/// </summary>
	public NativeDevice Native => new( Instance.Instance, PhysicalDevice, Vk.Device, Bindings.VkLoader.InstanceProcAddr, graphicsQueue.Family );

	/// <summary>The Vulkan loader's <c>vkGetInstanceProcAddr</c>, before any device is made (null without a loader).</summary>
	public static nint LoaderProcAddr => Bindings.VkLoader.TryLoad() ? Bindings.VkLoader.InstanceProcAddr : 0;

	/// <summary>
	/// Holds the graphics queue (family <see cref="NativeDevice.GraphicsFamily"/>, index 0) until disposed, for a library that
	/// submits to it itself: an OpenXR runtime does in <c>xrEndFrame</c> and its swap chain image calls, and Vulkan wants
	/// that synchronised with the device's own submissions and presents.
	/// </summary>
	public QueueLock LockGraphicsQueue() => new( graphicsQueue.HandleLock );

	/// <summary>A queue held by <see cref="LockGraphicsQueue"/>, released when disposed, on the thread that took it.</summary>
	public readonly ref struct QueueLock
	{
		readonly object handle;

		internal QueueLock( object handle )
		{
			this.handle = handle;
			System.Threading.Monitor.Enter( handle );
		}

		/// <summary>Lets the queue go.</summary>
		public void Dispose() => System.Threading.Monitor.Exit( handle );
	}

	/// <summary>
	/// An image something else made on this device (an OpenXR runtime's swap chain image) as a texture, as a swap chain's
	/// images are: the device makes its views, the owner keeps the image. Its layout is the caller's to track.
	/// </summary>
	public TextureHandle AddExternalImage( ulong image, in TextureInfo info ) => AddExternalTexture( image, info, ResolveFormat( info.Format ) );

	/// <summary>Forget an image <see cref="AddExternalImage"/> added, once the GPU is done with it.</summary>
	public void RemoveExternalImage( TextureHandle texture ) => RemoveExternalTexture( texture );

	/// <summary>A texture's Vulkan image, default view and format, for <see cref="Native"/>'s users.</summary>
	public NativeTexture NativeOf( TextureHandle texture )
	{
		ref var record = ref Get( texture );
		return new( record.Image, record.View, (int)record.Format, record.Info.Width, record.Info.Height );
	}
}
