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
		_thread?.Join( 500 );
		_thread = null;
	}

	internal static Lock NetworkThreadLock = new Lock();

	private static void RunThread()
	{
		try
		{
			while ( !_isClosing )
			{
				var system = System;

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
