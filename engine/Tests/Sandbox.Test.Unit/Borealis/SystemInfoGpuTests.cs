using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox.Engine;

namespace BorealisTests;

/// <summary>
/// <see cref="SystemInfo"/> reports the Borealis.Vulkan device's adapter, as games pick settings by GPU (Mow the Lawn
/// turns volumetric fog off on AMD): its driver version reads as Source 2 wrote it.
/// </summary>
[TestClass]
public class SystemInfoGpuTests
{
	[TestMethod]
	public void DriverVersionsDecodeAsSource2Does()
	{
		Assert.AreEqual( "2.0.279", AdapterInfo.DecodeDriverVersion( 0x1002, (2u << 22) | 279u ) );
		Assert.AreEqual( "551.86.0.0", AdapterInfo.DecodeDriverVersion( 0x10DE, (551u << 22) | (86u << 14) ) );
	}
}
