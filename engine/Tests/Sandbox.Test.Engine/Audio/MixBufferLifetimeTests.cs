using Sandbox.Audio;
using System;
using System.Runtime.CompilerServices;

namespace EngineTests;

// A channel points into its parent's memory, so another thread can still be writing through it when the parent is disposed
[TestClass]
public class MixBufferLifetimeTests
{
	[MethodImpl( MethodImplOptions.NoInlining )]
	static (WeakReference Parent, MixBuffer Channel) DisposedWithAChannelKept()
	{
		var parent = new MultiChannelBuffer( 2 );
		var channel = parent.Get( 0 );
		parent.Dispose();
		return (new WeakReference( parent ), channel);
	}

	[TestMethod]
	public void ChannelKeepsItsParentsMemoryAlive()
	{
		var (parent, channel) = DisposedWithAChannelKept();

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		Assert.IsTrue( parent.IsAlive, "The parent's memory was freed while a channel of it was still reachable" );
		Assert.ThrowsException<ObjectDisposedException>( channel.Silence );
		GC.KeepAlive( channel );
	}
}
