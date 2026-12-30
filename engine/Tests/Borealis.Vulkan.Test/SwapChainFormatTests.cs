using Borealis.Vulkan;
using Borealis.Vulkan.Bindings;

namespace BorealisVulkanTests;

/// <summary>Which surface format a swap chain presents in (<see cref="SwapChain.ChooseFormat"/>). Needs no GPU.</summary>
[TestClass]
public class SwapChainFormatTests
{
	static readonly VkSurfaceFormatKHR Srgb = new() { format = VkFormat.B8G8R8A8Srgb, colorSpace = Vk.ColorSpaceSrgbNonlinear };
	static readonly VkSurfaceFormatKHR Linear = new() { format = VkFormat.B8G8R8A8Unorm, colorSpace = Vk.ColorSpaceSrgbNonlinear };
	static readonly VkSurfaceFormatKHR TenBit = new() { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = Vk.ColorSpaceSrgbNonlinear };
	static readonly VkSurfaceFormatKHR ScRgb = new() { format = VkFormat.R16G16B16A16Sfloat, colorSpace = Vk.ColorSpaceExtendedSrgbLinear };
	static readonly VkSurfaceFormatKHR Hdr10 = new() { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = Vk.ColorSpaceHdr10St2084 };

	static void AssertChosen( VkSurfaceFormatKHR format, SwapChainColorSpace space, bool linear, bool hdr, params VkSurfaceFormatKHR[] formats )
	{
		var (chosen, colorSpace) = SwapChain.ChooseFormat( formats, linear, hdr );
		Assert.AreEqual( (format.format, format.colorSpace, space), (chosen.format, chosen.colorSpace, colorSpace) );
	}

	[TestMethod]
	public void HdrPrefersScRgbThenHdr10()
	{
		AssertChosen( ScRgb, SwapChainColorSpace.ScRgb, true, true, Linear, Hdr10, ScRgb );
		AssertChosen( Hdr10, SwapChainColorSpace.Hdr10, true, true, Linear, TenBit, Hdr10 );
		AssertChosen( Linear, SwapChainColorSpace.Srgb, true, true, TenBit, Linear, Srgb );
	}

	[TestMethod]
	public void SdrNeverTakesAnHdrFormat()
	{
		AssertChosen( Linear, SwapChainColorSpace.Srgb, true, false, ScRgb, Hdr10, Srgb, Linear );
		AssertChosen( Srgb, SwapChainColorSpace.Srgb, false, false, ScRgb, Hdr10, Linear, Srgb );

		// Neither 8-bit format: an sRGB one, though an HDR one is listed first
		AssertChosen( TenBit, SwapChainColorSpace.Srgb, true, false, ScRgb, Hdr10, TenBit );
	}
}
