using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// When waiting replacements (streamed textures' new images, <see cref="Device.Replace"/>) are swapped in, each swap a wait for
/// the GPU: after <see cref="Device.ReplaceAfterFrames"/> frames and <see cref="Device.ReplaceAfterSeconds"/> seconds both.
/// No device needed.
/// </summary>
[TestClass]
public class ReplacementTimingTests
{
	[TestMethod]
	public void DueAfterFramesAndSecondsBoth()
	{
		Assert.IsTrue( Device.ReplacementsDue( 16, 0, 16, 0 ), "frames alone with no seconds asked" );
		Assert.IsFalse( Device.ReplacementsDue( 15, 10, 16, 0 ), "not before the frames" );
		Assert.IsFalse( Device.ReplacementsDue( 300, 0.5, 16, 1 ), "hundreds of frames in half a second wait for the second" );
		Assert.IsTrue( Device.ReplacementsDue( 300, 1.0, 16, 1 ) );
	}

	[TestMethod]
	public void BigPagesArePowersOfTwo()
	{
		Assert.AreEqual( 8L << 20, CommandList.BigPageSize( (4 << 20) + 1 ), "at least twice the biggest page" );
		Assert.AreEqual( 16L << 20, CommandList.BigPageSize( 9 << 20 ) );
		Assert.AreEqual( 16L << 20, CommandList.BigPageSize( 16 << 20 ) );
		Assert.AreEqual( 32L << 20, CommandList.BigPageSize( (16 << 20) + 1 ) );
	}
}
