using System.Collections;
using System.Reflection;
using Sandbox;
using Sandbox.Audio;

namespace AudioTests;

[TestClass]
[DoNotParallelize]
public class DedicatedServerAudioTests
{
	[TestMethod]
	public void AudioGameObjectSystemsSkipRegistrationAndUpdateOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		var disposablesField = typeof( GameObjectSystem ).GetField( "disposables", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( dedicatedProp );
		Assert.IsNotNull( disposablesField );

		var previousDedicated = Application.IsDedicatedServer;

		try
		{
			dedicatedProp.SetValue( null, true );

			using var dsp = new DspVolumeGameSystem( null );
			using var soundscape = new SceneSoundscapeSystem( null );
			using var sim = new SoundSimulationSystem( null );

			Assert.AreEqual( 0, ((ICollection)disposablesField.GetValue( dsp )).Count );
			Assert.AreEqual( 0, ((ICollection)disposablesField.GetValue( soundscape )).Count );
			Assert.AreEqual( 0, ((ICollection)disposablesField.GetValue( sim )).Count );

			// Calling Update directly must also short-circuit before touching Scene.
			dsp.Update();
			soundscape.Update();
			sim.Update();
		}
		finally
		{
			dedicatedProp.SetValue( null, previousDedicated );
		}
	}

	[TestMethod]
	public void MixingThreadUpdateGlobalsSkipsSnapshotBuildOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		Assert.IsNotNull( dedicatedProp );

		var previousDedicated = Application.IsDedicatedServer;

		try
		{
			dedicatedProp.SetValue( null, true );
			var beforeServer = MixingThread.LastSnapshot;
			MixingThread.UpdateGlobals();
			Assert.AreEqual( beforeServer, MixingThread.LastSnapshot, "Dedicated servers must not build voice snapshots." );

			dedicatedProp.SetValue( null, false );
			var beforeClient = MixingThread.LastSnapshot;
			MixingThread.UpdateGlobals();
			Assert.AreEqual( beforeClient + 1, MixingThread.LastSnapshot, "Non-dedicated processes must keep building voice snapshots." );
		}
		finally
		{
			dedicatedProp.SetValue( null, previousDedicated );
		}
	}

	[TestMethod]
	public void AudioEngineTickSkipsOnDedicatedServerWithoutWindowOrDevice()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		Assert.IsNotNull( dedicatedProp );

		var previousDedicated = Application.IsDedicatedServer;

		try
		{
			dedicatedProp.SetValue( null, true );
			AudioEngine.Tick();
		}
		finally
		{
			dedicatedProp.SetValue( null, previousDedicated );
		}
	}

	[TestMethod]
	public void DisposedListenerDoesNotAccumulateInRemovedListOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		Assert.IsNotNull( dedicatedProp );

		var previousDedicated = Application.IsDedicatedServer;
		Listener.Clear();

		try
		{
			dedicatedProp.SetValue( null, true );
			var serverListener = new Listener( null );
			serverListener.Dispose();
			Assert.AreEqual( 0, Listener.RemovedList.Count, "Dedicated servers skip MixingThread.BuildSnapshot, so disposed listeners must not leak into Listener.RemovedList." );

			dedicatedProp.SetValue( null, false );
			var clientListener = new Listener( null );
			clientListener.Dispose();
			Assert.AreEqual( 1, Listener.RemovedList.Count, "Non-dedicated processes must still report removed listeners to MixingThread." );
		}
		finally
		{
			Listener.Clear();
			dedicatedProp.SetValue( null, previousDedicated );
		}
	}
}
