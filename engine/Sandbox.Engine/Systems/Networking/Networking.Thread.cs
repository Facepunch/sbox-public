using System.Threading;

namespace Sandbox;

public static partial class Networking
{
	private static bool _isClosing;
	private static Thread _thread;

	internal static void StartThread()
	{
		_isClosing = false;

		_thread = new Thread( RunThread )
		{
			Name = "Networking (managed)",
			Priority = ThreadPriority.AboveNormal,
			IsBackground = true
		};

		_thread.Start();
	}

	internal static void StopThread()
	{
		_isClosing = true;
		_systemSet.Set();
		_thread?.Join( 500 );
		_thread = null;
	}

	// Set when a session starts, a lobby socket registers, or the thread is told to stop: with nothing to pump, the thread
	// sleeps on this rather than waking every millisecond. No spinning before it sleeps: it waits for work, not the next step.
	static readonly ManualResetEventSlim _systemSet = new( false, 0 );

	internal static void WakeThread() => _systemSet.Set();

	internal static Lock NetworkThreadLock = new Lock();

	private static void RunThread()
	{
		try
		{
			while ( !_isClosing )
			{
				var system = System;

				// Lobby sockets outlive their session while they drain queued messages
				if ( system is null && !Network.SteamLobbySocket.HasNetworkThreadSockets )
				{
					// Reset first, then look again: work added in between has set it since, so the wait returns at once
					_systemSet.Reset();
					if ( System is null && !Network.SteamLobbySocket.HasNetworkThreadSockets && !_isClosing ) _systemSet.Wait( 1000 );
					continue;
				}

				if ( system is not null )
				{
					lock ( NetworkThreadLock )
					{
						system.ProcessMessagesInThread();
					}
				}

				Network.SteamLobbySocket.ProcessLobbyMessagesInThread();

				Thread.Sleep( 1 );
			}

			Network.SteamLobbySocket.ProcessLobbyMessagesInThread();
		}
		catch ( System.Exception e )
		{
			Log.Error( e, "Network Thread Error" );
		}
	}
}
