using Borealis.Vulkan;
using Borealis.Vulkan.Bindings;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

[TestClass]
public unsafe class LoaderVersionTests
{
	[UnmanagedCallersOnly]
	static VkResult Version11( uint* version )
	{
		*version = Vk.ApiVersion12 - 1; // Highest 1.1 patch version.
		return VkResult.Success;
	}

	[UnmanagedCallersOnly]
	static VkResult Version12( uint* version )
	{
		*version = Vk.ApiVersion12;
		return VkResult.Success;
	}

	[UnmanagedCallersOnly]
	static VkResult FailedQuery( uint* version )
	{
		*version = Vk.ApiVersion13;
		return VkResult.ErrorOutOfHostMemory;
	}

	[TestMethod]
	public void AcceptsVulkan12Loader() => Device.CheckLoaderVersion( &Version12 );

	[TestMethod]
	public void RejectsVulkan11Loader()
	{
		var error = Assert.ThrowsException<GpuException>( () => Device.CheckLoaderVersion( &Version11 ) );
		Assert.AreEqual( "loader", error.Stage );
		StringAssert.Contains( error.Message, "1.1" );
		StringAssert.Contains( error.Message, "1.2" );
	}

	[TestMethod]
	public void MissingQueryMeansVulkan10()
	{
		var error = Assert.ThrowsException<GpuException>( () => Device.CheckLoaderVersion( null ) );
		Assert.AreEqual( "loader", error.Stage );
		StringAssert.Contains( error.Message, "1.0" );
	}

	[TestMethod]
	public void FailedQueryPreservesResultAndIgnoresVersion()
	{
		var error = Assert.ThrowsException<GpuException>( () => Device.CheckLoaderVersion( &FailedQuery ) );
		Assert.AreEqual( "loader", error.Stage );
		Assert.AreEqual( "vkEnumerateInstanceVersion", error.Call );
		Assert.AreEqual( (int)VkResult.ErrorOutOfHostMemory, error.Result );
	}
}
