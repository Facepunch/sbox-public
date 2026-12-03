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

	/// <summary>A texture's Vulkan image, default view and format, for <see cref="Native"/>'s users.</summary>
	public NativeTexture NativeOf( TextureHandle texture )
	{
		ref var record = ref Get( texture );
		return new( record.Image, record.View, (int)record.Format, record.Info.Width, record.Info.Height );
	}
}
