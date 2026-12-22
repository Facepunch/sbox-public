using Sandbox;

namespace BorealisTests;

/// <summary>
/// The startup line says the validation the device has, not what the command line asked for: asked for without the layer
/// installed, it said "validation on" and a run without errors passed for a validated one.
/// </summary>
[TestClass]
public class ValidationDescriptionTests
{
	static Graphics.DeviceSettings Asked( bool validation = false, bool gpuAssisted = false, bool descriptors = false, bool sync = false )
		=> new( validation, gpuAssisted, descriptors, sync, false, false, false, null, null );

	[TestMethod]
	public void SaysWhatTheDeviceHas()
	{
		Assert.AreEqual( "", Graphics.DescribeValidation( Asked(), false ) );
		Assert.AreEqual( ", validation on", Graphics.DescribeValidation( Asked( validation: true ), true ) );
		Assert.AreEqual( ", validation on (GPU-assisted with descriptors)", Graphics.DescribeValidation( Asked( descriptors: true ), true ) );
		Assert.AreEqual( ", validation on (GPU-assisted, synchronization)", Graphics.DescribeValidation( Asked( gpuAssisted: true, sync: true ), true ) );
		Assert.AreEqual( ", validation unavailable", Graphics.DescribeValidation( Asked( validation: true ), false ) );
		Assert.AreEqual( ", validation unavailable", Graphics.DescribeValidation( Asked( sync: true ), false ) );
	}
}
