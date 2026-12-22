using Sandbox.Tasks;
using System;
using System.Runtime.CompilerServices;

namespace SystemTests;

/// <summary>
/// A context that warns about work that doesn't yield keeps each job for its watchdog to look at. It keeps nothing of a job
/// once the job has run: a closed game's callback held there kept the game's scene alive.
/// </summary>
[TestClass]
public class SyncContextWatchdogTests
{
	sealed class Held
	{
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static WeakReference PostAndRun( ExpirableSynchronizationContext context )
	{
		var held = new Held();
		context.Post( static state => GC.KeepAlive( state ), held );
		context.ProcessQueue();
		return new WeakReference( held );
	}

	[TestMethod]
	public void WorkThatRanIsNotKeptForTheWatchdog()
	{
		var context = new ExpirableSynchronizationContext( true );
		try
		{
			var held = PostAndRun( context );
			// ProcessQueue releases completed jobs' state immediately, even before the watchdog drains them.
			for ( int i = 0; i < 5 && held.IsAlive; i++ )
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
			}

			Assert.IsFalse( held.IsAlive, "the finished job's state is still held" );
			GC.KeepAlive( context );
		}
		finally { context.Close(); }
	}
}
