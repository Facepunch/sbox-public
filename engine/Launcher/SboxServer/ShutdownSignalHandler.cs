using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Intercepts POSIX termination signals (<c>SIGTERM</c> and <c>SIGINT</c>) so the dedicated server
/// can shut down cleanly on <c>docker stop</c>, <c>systemctl stop</c>, or Ctrl+C. The first signal
/// cancels immediate termination and requests an orderly engine exit; any subsequent signal is left
/// uncancelled so a wedged server can still be terminated immediately.
/// </summary>
internal sealed class ShutdownSignalHandler : IDisposable
{
	readonly Action<PosixSignal> onFirstSignal;
	PosixSignalRegistration sigTerm;
	PosixSignalRegistration sigInt;
	int signalCount;
	int disposed;

	internal bool ShutdownRequested => Volatile.Read( ref signalCount ) > 0;
	internal bool HasActiveRegistrations => sigTerm is not null || sigInt is not null;

	public ShutdownSignalHandler( Action<PosixSignal> onFirstSignal, bool registerNativeSignals = true )
	{
		this.onFirstSignal = onFirstSignal ?? throw new ArgumentNullException( nameof( onFirstSignal ) );

		if ( registerNativeSignals )
		{
			sigTerm = TryRegister( PosixSignal.SIGTERM );
			try
			{
				sigInt = TryRegister( PosixSignal.SIGINT );
			}
			catch
			{
				sigTerm?.Dispose();
				sigTerm = null;
				throw;
			}
		}
	}

	PosixSignalRegistration TryRegister( PosixSignal signal )
	{
		try
		{
			return PosixSignalRegistration.Create( signal, OnSignal );
		}
		catch ( PlatformNotSupportedException )
		{
			return null;
		}
	}

	void OnSignal( PosixSignalContext context )
	{
		if ( TryHandleSignal( context.Signal ) )
		{
			context.Cancel = true;
		}
	}

	/// <summary>
	/// Handles a termination signal. Returns <c>true</c> on the first signal (when the caller should
	/// cancel immediate termination and request graceful shutdown), and <c>false</c> on subsequent
	/// signals or after disposal (allowing default OS termination to proceed).
	/// </summary>
	internal bool TryHandleSignal( PosixSignal signal )
	{
		if ( Volatile.Read( ref disposed ) != 0 )
			return false;

		if ( Interlocked.Increment( ref signalCount ) != 1 )
			return false;

		onFirstSignal( signal );
		return true;
	}

	public void Dispose()
	{
		if ( Interlocked.Exchange( ref disposed, 1 ) != 0 )
			return;

		sigTerm?.Dispose();
		sigTerm = null;

		sigInt?.Dispose();
		sigInt = null;
	}
}
