using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTests;

// Concat and SelectMany build in arrays rented from ArrayPool<T>.Shared. A framework collection another thread empties
// and refills while they read it must never leave the previous renter's data in the result: its items are never 0xEE,
// and trusted code leaves 0xEE in the pooled array before every run. On a stock runtime a HashSet's race shows it within
// 25 ms; a List's showed nothing in 20 s, so it isn't raced.
[TestClass]
[DoNotParallelize]
public class LinqPooledArrayRaceTest
{
	static readonly TimeSpan RaceTime = TimeSpan.FromMilliseconds( 250 );

	// Each side of a race that showed nothing has to have run at least this many times
	const int MinimumRuns = 100;

	static IEnumerable<byte> Lazy( int count )
	{
		for ( var i = 0; i < count; i++ )
			yield return (byte)i;
	}

	static void Race( ICollection<byte> collection, Func<IEnumerable<byte>, IReadOnlyList<byte>> run, string name )
	{
		using var stop = new CancellationTokenSource();
		var mutations = 0;
		var mutator = Task.Run( () =>
		{
			while ( !stop.IsCancellationRequested )
			{
				collection.Clear();
				foreach ( var item in Lazy( 100 ) )
					collection.Add( item );
				mutations++;
			}
		} );

		var completed = 0;
		try
		{
			var timer = System.Diagnostics.Stopwatch.StartNew();
			while ( timer.Elapsed < RaceTime || mutations < MinimumRuns )
			{
				if ( timer.Elapsed > RaceTime * 20 ) break;

				var secret = ArrayPool<byte>.Shared.Rent( 100 );
				secret.AsSpan().Fill( 0xEE );
				ArrayPool<byte>.Shared.Return( secret );

				IReadOnlyList<byte> result;
				try { result = run( collection ); }
				catch ( InvalidOperationException ) { continue; }
				catch ( ArgumentException ) { continue; }
				catch ( IndexOutOfRangeException ) { continue; }

				completed++;
				Assert.IsFalse( result.Contains( (byte)0xEE ), $"{name} returned another renter's data while another thread changed its source" );
			}
		}
		finally
		{
			stop.Cancel();
			try { mutator.Wait(); } catch ( AggregateException ) { }
		}

		Assert.IsTrue( completed >= MinimumRuns && mutations >= MinimumRuns, $"{name}: {completed} runs finished and the source changed {mutations} times, too few to race" );
	}

	static readonly (string Name, Func<IEnumerable<byte>, IReadOnlyList<byte>> Run)[] Operations =
	[
		("Concat.ToArray", c => Lazy( 8 ).Concat( c ).Concat( Lazy( 8 ) ).ToArray()),
		("SelectMany.ToArray", c => new[] { Lazy( 8 ), c, Lazy( 8 ) }.SelectMany( x => x ).ToArray()),
		("SelectMany.ToList", c => new[] { Lazy( 8 ), c, Lazy( 8 ) }.SelectMany( x => x ).ToList()),
	];

	[TestMethod]
	public void ShrinkingFrameworkCollections_NeverLeaveStaleData()
	{
		foreach ( var (name, run) in Operations )
			Race( new HashSet<byte>( Lazy( 100 ) ), run, $"{name} over HashSet<byte>" );
	}
}
