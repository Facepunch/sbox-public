using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// Beats while the system has the main thread in a loop of its own, as it does in a drag to another program. Only
/// Windows does that to us.
/// </summary>
internal static class Heartbeat
{
	const uint Milliseconds = 10;

	static nuint _timer;
	static bool _beating;

	/// <summary>
	/// Start or stop, on the main thread. The system's loop has to be running for it to beat.
	/// </summary>
	public static unsafe void Set( bool running )
	{
		if ( !OperatingSystem.IsWindows() || running == (_timer != 0) ) return;

		if ( running )
		{
			_timer = SetTimer( IntPtr.Zero, 0, Milliseconds, (IntPtr)(delegate* unmanaged[Stdcall]< IntPtr, uint, nuint, uint, void >)&OnTimer );
			return;
		}

		KillTimer( IntPtr.Zero, _timer );
		_timer = 0;
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvStdcall )] )]
	static void OnTimer( IntPtr window, uint message, nuint id, uint time )
	{
		// A frame can pump messages, and another beat with them
		if ( _beating ) return;
		_beating = true;

		try
		{
			ManagedTools.OnQtHeartbeat();
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
		finally
		{
			_beating = false;
		}
	}

	[DllImport( "user32.dll" )]
	static extern nuint SetTimer( IntPtr window, nuint id, uint milliseconds, IntPtr callback );

	[DllImport( "user32.dll" )]
	static extern int KillTimer( IntPtr window, nuint id );
}
