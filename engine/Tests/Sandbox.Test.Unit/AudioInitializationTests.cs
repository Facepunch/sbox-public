using Sandbox.Audio;

namespace Sandbox.Test;

/// <summary>
/// Keeps managed audio defaults usable by tests that have not loaded the native engine.
/// </summary>
[TestClass]
public class AudioInitializationTests
{
	/// <summary>
	/// Reading the default channel count must not call an uninitialized native function pointer.
	/// </summary>
	[TestMethod]
	public void ManagedAudioDefaultsDoNotRequireNativeInterop()
	{
		Assert.AreEqual( 2, AudioEngine.ChannelCount );
	}
}

/// <summary>
/// Covers making physics worlds in a process that never booted the engine.
/// </summary>
[TestClass]
public class PhysicsInitializationTests
{
	/// <summary>
	/// A 3D world is refused before the constructor makes its native call. Interop isn't bound here, so a missing refusal
	/// throws the binding's own exception. With interop bound, the same call reads a null physics system and ends the process.
	/// </summary>
	[TestMethod]
	public void PhysicsWorldRefusedWithoutEngineBoot()
	{
		Assert.IsFalse( Application.IsInitialized );
		Assert.ThrowsException<System.InvalidOperationException>( () => new PhysicsWorld() );
	}
}
