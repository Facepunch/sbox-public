using Sandbox.Tasks;
using Sandbox.Diagnostics;
using System.Threading.Tasks;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;

namespace Sandbox.Tasks;

/// <summary>
/// A closed game's plain <see cref="Task.Delay(int)"/> calls still waiting. The runtime's timer keeps each one, and through
/// its continuation the game's async method, its assembly context, its statics and its last scene, until it's due: minutes
/// for a game that waits for its next event. When it's due the method runs game code from an assembly that's unloading.
/// Dropping the timer lets all of it go and runs nothing.
/// </summary>
internal static class ClosedGameDelays
{
	const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

	/// <summary>
	/// Cancel the timers of plain delays (not those with a cancellation token, which their owners cancel) whose every
	/// continuation is an async method declared in a collectible assembly whose context is unloading. How many it dropped.
	/// </summary>
	internal static int Drop() => Drop( IsUnloading );

	static bool IsUnloading( Type stateMachine )
	{
		var assembly = stateMachine.Assembly;
		if ( !assembly.IsCollectible ) return false;

		var context = AssemblyLoadContext.GetLoadContext( assembly );
		return context is not null && !AssemblyLoadContext.All.Contains( context );
	}

	/// <summary><see cref="Drop()"/> for the async methods <paramref name="closed"/> picks by their state machine type.</summary>
	internal static int Drop( Func<Type, bool> closed )
	{
		var dropped = 0;
		foreach ( var delay in PendingDelays() )
		{
			if ( !AllContinuationsIn( delay, closed ) ) continue;
			if ( delayTimer?.GetValue( delay ) is not IDisposable timer ) continue;

			timer.Dispose();
			dropped++;
		}

		return dropped;
	}

	static readonly Type delayPromise = typeof( Task ).GetNestedType( "DelayPromise", BindingFlags.NonPublic );
	static readonly FieldInfo delayTimer = delayPromise?.GetField( "_timer", Fields );
	static readonly FieldInfo continuationObject = typeof( Task ).GetField( "m_continuationObject", Fields );
	static readonly Type timerQueue = typeof( Timer ).Assembly.GetType( "System.Threading.TimerQueue" );
	static readonly PropertyInfo queues = timerQueue?.GetProperty( "Instances", Fields );
	static readonly PropertyInfo queueLock = timerQueue?.GetProperty( "SharedLock", Fields );
	static readonly FieldInfo shortTimers = timerQueue?.GetField( "_shortTimers", Fields );
	static readonly FieldInfo longTimers = timerQueue?.GetField( "_longTimers", Fields );
	static readonly Type queueTimer = typeof( Timer ).Assembly.GetType( "System.Threading.TimerQueueTimer" );
	static readonly FieldInfo timerNext = queueTimer?.GetField( "_next", Fields );
	static readonly FieldInfo timerState = queueTimer?.GetField( "_state", Fields );

	/// <summary>Plain delays the runtime's timer queues hold now; none if its internals aren't as expected.</summary>
	static List<Task> PendingDelays()
	{
		var found = new List<Task>();
		if ( delayTimer is null || continuationObject is null || shortTimers is null || longTimers is null || timerNext is null || timerState is null )
			return found;

		if ( queues?.GetValue( null ) is not Array all ) return found;

		foreach ( var queue in all )
		{
			if ( queue is null || queueLock?.GetValue( queue ) is not Lock gate ) continue;

			using ( gate.EnterScope() )
			{
				foreach ( var list in new[] { shortTimers, longTimers } )
				{
					for ( var timer = list.GetValue( queue ); timer is not null; timer = timerNext.GetValue( timer ) )
					{
						if ( timerState.GetValue( timer ) is Task delay && delay.GetType() == delayPromise ) found.Add( delay );
					}
				}
			}
		}

		return found;
	}

	/// <summary>Whether the delay has continuations and each one resumes an async method <paramref name="closed"/> picks.</summary>
	static bool AllContinuationsIn( Task delay, Func<Type, bool> closed )
	{
		var continuations = continuationObject.GetValue( delay );
		if ( continuations is List<object> list )
		{
			lock ( list )
			{
				if ( list.Count == 0 ) return false;
				foreach ( var continuation in list )
				{
					if ( StateMachineOf( continuation ) is not { } type || !closed( type ) ) return false;
				}
			}

			return true;
		}

		return StateMachineOf( continuations ) is { } single && closed( single );
	}

	/// <summary>The async method's state machine type a continuation resumes, or null if it isn't one.</summary>
	static Type StateMachineOf( object continuation )
	{
		// An await on a context or with its own execution context wraps the box's MoveNext in an action
		if ( continuation is not null && continuation is not Action && continuation is not Task )
		{
			continuation = continuation.GetType().GetField( "m_action", Fields )?.GetValue( continuation );
		}

		var box = continuation is Action action ? action.Target : continuation;
		if ( box is null ) return null;

		var type = box.GetType();
		if ( !type.IsGenericType || type.GetInterface( "System.Runtime.CompilerServices.IAsyncStateMachineBox" ) is null ) return null;

		var arguments = type.GetGenericArguments();
		return arguments.Length == 2 && typeof( System.Runtime.CompilerServices.IAsyncStateMachine ).IsAssignableFrom( arguments[1] ) ? arguments[1] : null;
	}
}
