using System;
using System.Collections.Generic;
using System.Linq;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisTests;

/// <summary>
/// The process's Borealis.Vulkan startup failures as the crash reporter gets them (<see cref="Sandbox.BorealisVulkanStartup"/>):
/// any failure starting it is a startup failure with a stage (the Vulkan library not loading at <c>loader</c>, anything
/// else once the device was asked for at <c>setup</c>), and a window without a swap chain is reported at <c>swap_chain</c>
/// with its GPU, without ending the process.
/// </summary>
[TestClass]
public class BorealisVulkanStartupTests
{
	sealed class FakeReporter : ICrashReporter
	{
		public readonly Dictionary<string, string> Tags = new();
		public readonly List<(string Message, bool Exiting, string[] Fingerprint)> Sent = new();
		public string[] Fingerprint = [];

		public void SetTag( string key, string value )
		{
			if ( value is null ) Tags.Remove( key );
			else Tags[key] = value;
		}

		public void Breadcrumb( string category, string text ) { }

		public void SetFingerprint( string part1, string part2 = null, string part3 = null ) => Fingerprint = new[] { part1, part2, part3 }.Where( p => p is not null ).ToArray();

		public void Send( string message, bool exiting = true, GpuCrashReport report = null ) => Sent.Add( (message, exiting, Fingerprint) );

		public nint ThreadCrashContext() => 0;

		public nint PipelineLayoutCreates() => 0;
	}

	[TestMethod]
	public void VulkanLibraryNotLoadingIsTheLoaderStage()
	{
		var failure = Sandbox.BorealisVulkanStartup.AsStartupFailure( new DllNotFoundException( "vulkan-1.dll" ), null );
		Assert.AreEqual( "loader", failure.Stage );
		Assert.AreEqual( "DllNotFoundException", failure.Call );
		Assert.AreEqual( 0, failure.Adapters.Count );
		Assert.IsInstanceOfType<DllNotFoundException>( failure.InnerException );
	}

	[TestMethod]
	public void AnythingElseIsTheSetupStage()
	{
		var failure = Sandbox.BorealisVulkanStartup.AsStartupFailure( new InvalidOperationException( "the backend's content couldn't be found" ), null );
		Assert.AreEqual( "setup", failure.Stage );
		Assert.AreEqual( "InvalidOperationException", failure.Call );

		var fake = new FakeReporter();
		Device.ReportStartupFailure( failure, fake );
		Assert.AreEqual( "setup", fake.Tags["gpu_startup_failure"] );
		Assert.AreEqual( "InvalidOperationException", fake.Tags["gpu_startup_call"] );
		Assert.AreEqual( "the backend's content couldn't be found", fake.Tags["gpu_startup_reason"] );
		Assert.IsTrue( fake.Sent.Single().Exiting );
	}

	[TestMethod]
	public void AFailureWithItsStageIsKept()
	{
		var thrown = new GpuException( "no GPU", "adapter", [], null );
		Assert.AreSame( thrown, Sandbox.BorealisVulkanStartup.AsStartupFailure( thrown, null ) );
	}

	[TestMethod]
	public void SwapChainFailureNamesTheGpuAndTheProcessGoesOn()
	{
		var fake = new FakeReporter();
		var adapter = new AdapterInfo { Name = "Test GPU", VendorId = 0x10DE, DeviceId = 0x2684, DriverVersion = "566.36", ApiVersion = "1.4.0" };
		Sandbox.BorealisVulkanStartup.ReportSwapChainFailure( adapter, new GpuException( "the surface can't be presented to" ), fake );

		Assert.AreEqual( "swap_chain", fake.Tags["gpu_startup_failure"] );
		Assert.AreEqual( "nvidia", fake.Tags["gpu_vendor"] );
		Assert.AreEqual( "0x10DE:0x2684", fake.Tags["gpu_device_id"] );
		Assert.AreEqual( "566.36", fake.Tags["gpu_driver"] );
		Assert.AreEqual( "the surface can't be presented to", fake.Tags["gpu_startup_reason"] );
		var sent = fake.Sent.Single();
		Assert.IsFalse( sent.Exiting );
		Assert.AreEqual( "swap_chain", sent.Fingerprint[1] );
		Assert.AreEqual( 0, fake.Fingerprint.Length, "cleared for the reports that follow" );
	}
}
