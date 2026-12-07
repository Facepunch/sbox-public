using Sandbox;
using System;
using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// Plain line-based command input for when the overlay can't be used (e.g. docker, systemd, pipes).
/// Lines are read on a background thread and run as console commands on the main thread.
/// </summary>
internal class StdinConsole
{
	readonly ConcurrentQueue<string> lines = new();

	public StdinConsole()
	{
		var thread = new Thread( ReadLoop )
		{
			Name = "Stdin Console",
			IsBackground = true
		};

		thread.Start();
	}

	void ReadLoop()
	{
		try
		{
			// ReadLine returns null at EOF (closed or /dev/null stdin), which ends the loop
			while ( Console.In.ReadLine() is { } line )
			{
				lines.Enqueue( line );
			}
		}
		catch ( Exception )
		{
			// No usable stdin
		}
	}

	public void Update()
	{
		while ( lines.TryDequeue( out var line ) )
		{
			line = line.Trim();
			if ( line.Length == 0 ) continue;

			ConVarSystem.Run( line );
		}
	}
}
