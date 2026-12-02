using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

/// <summary>
/// A background thread's priority where <see cref="System.Threading.Thread.Priority"/> does nothing: on Linux .NET leaves
/// every thread at the process's nice value (the normal scheduler has a single priority), so a thread that should give way
/// to the frame's threads raises its own nice value instead. That needs no privilege but can't be undone (lowering a nice
/// value does), so only threads that stay below normal for good use it.
/// </summary>
internal static class ThreadNice
{
	/// <summary>For <see cref="System.Threading.ThreadPriority.Lowest"/>: about a seventieth of a normal thread's share of a busy processor.</summary>
	public const int Lowest = 19;

	/// <summary>
	/// Raise the calling thread's nice value to <paramref name="nice"/> on Linux, where the nice value is the thread's own;
	/// nothing elsewhere, or if it can't.
	/// </summary>
	public static void LowerCurrent( int nice )
	{
		if ( !OperatingSystem.IsLinux() ) return;

		try
		{
			// PRIO_PROCESS with who = 0: the calling thread
			setpriority( 0, 0, nice );
		}
		catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException )
		{
		}
	}

	[DllImport( "libc", EntryPoint = "setpriority" )]
	static extern int setpriority( int which, int who, int prio );
}
