using Borealis.Vulkan;
using Borealis.Vulkan.Bindings;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

[TestClass]
public unsafe class AdapterEnumerationTests
{
	// The count query always reports one GPU. The fill has the integrated one first and the discrete one second.
	[UnmanagedCallersOnly]
	static VkResult Underreported( nint instance, uint* count, nint* devices )
	{
		if ( devices == null )
		{
			*count = 1;
			return VkResult.Success;
		}

		devices[0] = 11;
		if ( *count < 2 ) return VkResult.Incomplete;
		devices[1] = 22;
		*count = 2;
		return VkResult.Success;
	}

	[TestMethod]
	public void IncompleteListStillOffersTheDiscreteGpu()
	{
		var devices = Device.EnumeratePhysicalDevices( 0, &Underreported );
		CollectionAssert.AreEqual( new nint[] { 11, 22 }, devices.ToArray() );
	}

	[UnmanagedCallersOnly]
	static VkResult Overreported( nint instance, uint* count, nint* devices )
	{
		*count = devices == null ? 2u : 1u;
		if ( devices != null ) devices[0] = 11;
		return VkResult.Success;
	}

	[TestMethod]
	public void OnlyWrittenHandlesAreConsidered()
	{
		var devices = Device.EnumeratePhysicalDevices( 0, &Overreported );
		CollectionAssert.AreEqual( new nint[] { 11 }, devices.ToArray() );
	}

	[UnmanagedCallersOnly]
	static VkResult AlwaysIncomplete( nint instance, uint* count, nint* devices )
	{
		*count = 1;
		return devices == null ? VkResult.Success : VkResult.Incomplete;
	}

	[TestMethod]
	public void PersistentIncompleteResultFailsInsteadOfRankingAPartialList()
	{
		var failed = Assert.ThrowsException<GpuException>( () => Device.EnumeratePhysicalDevices( 0, &AlwaysIncomplete ) );
		Assert.AreEqual( (int)VkResult.Incomplete, failed.Result );
		Assert.AreEqual( "vkEnumeratePhysicalDevices", failed.Call );
	}
}
