using Sandbox;
using Sandbox.Audio;
using System.Reflection;

namespace AudioTests;

[TestClass]
[DoNotParallelize]
public class VoiceManagerShutdownTests
{
	[TestMethod]
	public void VoiceManagerShutdownIsIdempotentWhenUnopened()
	{
		VoiceManager.Shutdown();
		VoiceManager.Shutdown();

		Assert.AreEqual( VoiceManager.MinLevel, VoiceManager.InputLevel );
		Assert.AreEqual( VoiceManager.MinLevel, VoiceManager.Level );
	}

	[TestMethod]
	public void AudioOutputDisconnectIsIdempotentWhenUnopened()
	{
		var isMainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static );
		Assert.IsNotNull( isMainThreadField );

		var wasMainThread = (bool)isMainThreadField.GetValue( null );
		ThreadSafe.MarkMainThread();
		try
		{
			AudioOutput.Disconnect();
			AudioOutput.Disconnect();

			Assert.IsFalse( AudioOutput.IsOpen );
			Assert.AreEqual( "", AudioOutput.DeviceId );
		}
		finally
		{
			isMainThreadField.SetValue( null, wasMainThread );
		}
	}
}
