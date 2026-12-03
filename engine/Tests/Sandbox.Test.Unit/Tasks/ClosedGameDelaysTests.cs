using Sandbox.Tasks;
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace TaskTests;

[TestClass]
[DoNotParallelize]
public class ClosedGameDelaysTests
{
	sealed class Held
	{
	}

	/// <summary>A game's async method waiting a long time on a plain delay, holding something of the game's.</summary>
	[MethodImpl( MethodImplOptions.NoInlining )]
	static async Task WaitLong( object held )
	{
		await Task.Delay( TimeSpan.FromMinutes( 10 ) );
		GC.KeepAlive( held );
	}

	static bool IsWaitLong( Type stateMachine ) => stateMachine.DeclaringType == typeof( ClosedGameDelaysTests ) && stateMachine.Name.Contains( nameof( WaitLong ) );

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference StartWaiting()
	{
		var held = new Held();
		Assert.IsFalse( WaitLong( held ).IsCompleted );
		return new WeakReference( held );
	}

	/// <summary>
	/// The runtime's timer keeps a pending delay, and through its continuation the waiting method and all it holds, until
	/// it's due. Dropping the delays whose continuations are all a closed game's lets them go; a delay nothing waits on, or
	/// one another method waits on, stays.
	/// </summary>
	[TestMethod]
	public void PendingDelaysOfClosedMethodsAreDropped()
	{
		var unawaited = Task.Delay( TimeSpan.FromMinutes( 10 ) );
		var held = StartWaiting();

		Assert.AreEqual( 1, ClosedGameDelays.Drop( IsWaitLong ), "the waiting method's delay" );
		Assert.AreEqual( 0, ClosedGameDelays.Drop( IsWaitLong ), "nothing more to drop" );
		Assert.IsFalse( unawaited.IsCompleted, "a delay nothing waits on is left alone" );

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.IsFalse( held.IsAlive, "the waiting method and what it held are let go" );
	}
}
