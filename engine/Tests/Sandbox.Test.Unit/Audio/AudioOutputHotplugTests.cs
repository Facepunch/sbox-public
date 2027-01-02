using Sandbox;
using Sandbox.Audio;
using System.Reflection;

namespace AudioTests;

[TestClass]
[DoNotParallelize]
public class AudioOutputHotplugTests
{
	[TestMethod]
	public void DeviceChangeEventTriggersSelectedDeviceValidationWithoutPolling()
	{
		var runningField = typeof( AudioOutput ).GetField( "running", BindingFlags.NonPublic | BindingFlags.Static );
		var deviceIdProperty = typeof( AudioOutput ).GetProperty( nameof( AudioOutput.DeviceId ), BindingFlags.NonPublic | BindingFlags.Static );
		var isMainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static );

		Assert.IsNotNull( runningField );
		Assert.IsNotNull( deviceIdProperty );
		Assert.IsNotNull( isMainThreadField );

		var wasMainThread = (bool)isMainThreadField.GetValue( null );
		ThreadSafe.MarkMainThread();
		try
		{
			AudioOutput.Disconnect();
			runningField.SetValue( null, true );
			deviceIdProperty.SetValue( null, "42" );

			// Without an SDL device-change event, Update must not poll Devices() or disconnect.
			AudioOutput.Update( false, 0 );
			Assert.IsTrue( (bool)runningField.GetValue( null ) );
			Assert.AreEqual( "42", AudioOutput.DeviceId );
			Assert.IsFalse( AudioOutput.DeviceListDirty );

			// An SDL hotplug event marks the device list dirty and clears the reconnect cooldown.
			AudioOutput.OnAudioDevicesChanged();
			Assert.IsTrue( AudioOutput.DeviceListDirty );
			Assert.AreEqual( 0L, AudioOutput.NextDeviceCheck );

			// On the next Update, the missing selected device is detected and disconnected.
			AudioOutput.Update( false, 0 );
			Assert.IsFalse( AudioOutput.DeviceListDirty );
			Assert.IsFalse( (bool)runningField.GetValue( null ) );
			Assert.AreEqual( "", AudioOutput.DeviceId );
		}
		finally
		{
			AudioOutput.Disconnect();
			isMainThreadField.SetValue( null, wasMainThread );
		}
	}

	[TestMethod]
	public void DeviceChangeEventKeepsDefaultDeviceRunningAndClearsDirtyFlag()
	{
		var runningField = typeof( AudioOutput ).GetField( "running", BindingFlags.NonPublic | BindingFlags.Static );
		var isMainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static );

		Assert.IsNotNull( runningField );
		Assert.IsNotNull( isMainThreadField );

		var wasMainThread = (bool)isMainThreadField.GetValue( null );
		ThreadSafe.MarkMainThread();
		try
		{
			AudioOutput.Disconnect();
			runningField.SetValue( null, true );

			AudioOutput.OnAudioDevicesChanged();
			Assert.IsTrue( AudioOutput.DeviceListDirty );
			Assert.AreEqual( 0L, AudioOutput.NextDeviceCheck );

			// Default device ("") follows SDL automatically and must remain running after consuming the dirty flag.
			AudioOutput.Update( false, 0 );
			Assert.IsFalse( AudioOutput.DeviceListDirty );
			Assert.IsTrue( (bool)runningField.GetValue( null ) );
			Assert.AreEqual( "", AudioOutput.DeviceId );
		}
		finally
		{
			AudioOutput.Disconnect();
			isMainThreadField.SetValue( null, wasMainThread );
		}
	}

	[TestMethod]
	public void DeviceChangeEventClearsReconnectCooldownWhenDisconnected()
	{
		var isMainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static );
		Assert.IsNotNull( isMainThreadField );

		var wasMainThread = (bool)isMainThreadField.GetValue( null );
		ThreadSafe.MarkMainThread();
		try
		{
			AudioOutput.Disconnect();
			Assert.IsTrue( AudioOutput.NextDeviceCheck > 0 );

			// Device arrival clears the reconnect cooldown immediately instead of waiting 2 seconds.
			AudioOutput.OnAudioDevicesChanged();
			Assert.IsTrue( AudioOutput.DeviceListDirty );
			Assert.AreEqual( 0L, AudioOutput.NextDeviceCheck );
		}
		finally
		{
			AudioOutput.Disconnect();
			isMainThreadField.SetValue( null, wasMainThread );
		}
	}
}
