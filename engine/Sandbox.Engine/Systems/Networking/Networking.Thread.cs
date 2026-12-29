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

	/// <summary>
	/// Stop the network thread and wait for it to finish. It calls Steam, which is shut down and unloaded after this,
	/// so it can't be left running however long its last pass takes.
	/// </summary>
	internal static void StopThread()
	{
		_isClosing = true;
		_systemSet.Set();
		_thread?.Join();
		_thread = null;
	}

	// Set when a session starts, a lobby socket registers, or the thread is told to stop: with nothing to pump, the thread
	// sleeps on this rather than waking every millisecond. No spinning before it sleeps: it waits for work, not the next step.
	static readonly ManualResetEventSlim _systemSet = new( false, 0 );

	internal static void WakeThread() => _systemSet.Set();

	// Set once a frame has queued its messages, so they go out now rather than after the thread's next sleep. A sleep is
	// 15.6 ms when Windows ignores our timer resolution, like for a minimized game.
	static readonly ManualResetEventSlim _sendsQueued = new( false, 0 );

	/// <summary>
	/// Have the network thread send what's queued now.
	/// </summary>
	internal static void SendQueuedNow() => _sendsQueued.Set();

	internal static Lock NetworkThreadLock = new Lock();

	private static void RunThread()
	{
		RealTimeSince lastError = 60;

		while ( !_isClosing )
		{
			// A pass that throws mustn't end the thread: nothing would be sent or received again, by anyone
			try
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

				_sendsQueued.Reset();

				if ( system is not null )
				{
					lock ( NetworkThreadLock )
					{
						system.ProcessMessagesInThread();
					}
				}

				Network.SteamLobbySocket.ProcessLobbyMessagesInThread();
			}
			catch ( System.Exception e )
			{
				// One that throws every pass would otherwise log a thousand times a second
				if ( lastError > 5 )
				{
					lastError = 0;
					Log.Error( e, "Network Thread Error" );
				}
			}

			_sendsQueued.Wait( 1 );
		}

		try
		{
			Network.SteamLobbySocket.ProcessLobbyMessagesInThread();
		}
		catch ( System.Exception e )
		{
			Log.Error( e, "Network Thread Error" );
		}
	}
}
