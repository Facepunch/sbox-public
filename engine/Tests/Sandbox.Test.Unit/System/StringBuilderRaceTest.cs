using System;
using System.Collections.Generic;
using System.Threading;

namespace SystemTests;

[TestClass]
[DoNotParallelize]
public class StringBuilderRaceTest
{
	/// <summary>
	/// Races appends on the real <see cref="System.Text.StringBuilder"/> against a length reset, which packages
	/// can do. The builder sits at its max capacity, so an append takes the expansion path and throws. A reset
	/// that lands between the append's room check and the expansion path's re-read of the chunk made the stock
	/// runtime copy the whole chunk's room from an 8 char source, past its end into the next object. Each
	/// source is followed by a 'Z' canary string, so any char that isn't an 'a' or the zero padding is memory
	/// the builder must not have read. Races at least a second, and until each resetter has run often enough for the race
	/// to mean something.
	/// </summary>
	[TestMethod]
	public void StringBuilderRaceDoesNotReadPastSource()
	{
		const int capacity = 128;
		const int sourceCount = 32;
		const int pairs = 2;
		const long minimum = 1000;
		var budget = TimeSpan.FromSeconds( 1 );
		var timeout = TimeSpan.FromSeconds( 30 );
		int pairsBelowMinimum = pairs;
		var appends = new long[pairs];
		var resets = new long[pairs];
		using var start = new ManualResetEventSlim();

		// Allocated in turn, so each source is followed in memory by a canary
		var sources = new string[sourceCount];
		var canaries = new string[sourceCount];
		for ( int i = 0; i < sourceCount; i++ )
		{
			sources[i] = new string( 'a', 8 );
			canaries[i] = new string( 'Z', 1024 );
		}

		bool stop = false;
		string leaked = null;
		var threads = new List<Thread>();
		var builders = new System.Text.StringBuilder[pairs];

		// A few writer and resetter pairs, each on its own builder, so a loaded machine still lines them up
		for ( int p = 0; p < pairs; p++ )
		{
			int pair = p;
			builders[pair] = new System.Text.StringBuilder( capacity, capacity );

			threads.Add( new Thread( () =>
			{
				start.Wait();
				int n = 0;
				while ( !Volatile.Read( ref stop ) )
				{
					appends[pair]++;
					var builder = Volatile.Read( ref builders[pair] );
					try
					{
						builder.Append( sources[n++ % sourceCount] );
					}
					catch ( ArgumentOutOfRangeException )
					{
						// Full, or the race was detected: both are fine
					}
					catch ( Exception )
					{
						// The stock runtime throws here after the over-read, from the negative remainder
						string text;
						try { text = builder.ToString(); }
						catch ( ArgumentOutOfRangeException ) { text = ""; }

						if ( text.AsSpan().IndexOfAnyExcept( "a\0" ) >= 0 )
						{
							Interlocked.CompareExchange( ref leaked, text, null );
							Volatile.Write( ref stop, true );
							break;
						}

						// The reset hid what was read: start over on a fresh builder
						Volatile.Write( ref builders[pair], new System.Text.StringBuilder( capacity, capacity ) );
					}
				}
			} )
			{ IsBackground = true } );

			threads.Add( new Thread( () =>
			{
				start.Wait();
				while ( !Volatile.Read( ref stop ) )
				{
					var builder = Volatile.Read( ref builders[pair] );
					if ( builder.Capacity == capacity && builder.Length > capacity - 8 )
					{
						builder.Length = 0;
						if ( ++resets[pair] == minimum )
							Interlocked.Decrement( ref pairsBelowMinimum );
					}
				}
			} )
			{ IsBackground = true } );
		}

		foreach ( var thread in threads ) thread.Start();

		start.Set();
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( !Volatile.Read( ref stop ) && clock.Elapsed < timeout )
		{
			if ( clock.Elapsed >= budget && Volatile.Read( ref pairsBelowMinimum ) == 0 )
				break;

			Thread.Sleep( 5 );
		}
		Volatile.Write( ref stop, true );

		foreach ( var thread in threads )
			Assert.IsTrue( thread.Join( TimeSpan.FromSeconds( 10 ) ), "Race thread didn't finish" );
		GC.KeepAlive( canaries );

		if ( leaked is not null )
		{
			var shown = new System.Text.StringBuilder();
			foreach ( char c in leaked )
				shown.Append( c is 'a' or 'Z' ? c.ToString() : c == '\0' ? "." : $"[{(int)c:X4}]" );
			Assert.Fail( $"StringBuilder read past an 8 char source: {shown}" );
		}

		// Both sides of every pair ran, or the race showed nothing
		for ( int p = 0; p < pairs; p++ )
			Assert.IsTrue( appends[p] >= minimum && resets[p] >= minimum, $"pair {p}: {appends[p]} appends and {resets[p]} resets in {clock.Elapsed.TotalSeconds:F1} s, too few to race" );

		// Single-threaded now, so this must hold whatever the race left
		foreach ( var builder in builders )
		{
			string rest;
			try { rest = builder.ToString(); }
			catch ( ArgumentOutOfRangeException ) { continue; }
			Assert.IsTrue( rest.AsSpan().IndexOfAnyExcept( "a\0" ) < 0, $"Builder holds foreign chars: {rest}" );
		}
	}
}
