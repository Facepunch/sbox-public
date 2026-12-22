using System;
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code that makes a span over a field holding an array, while another thread keeps switching the field between
// a short and a long array. A span's length check and the data it reads have to come from the same load of the field.
// The stock JIT numbers an element address by the liberal value of its array, so CSE takes the span over a reload of
// the field to be the span over the earlier load: it checks the long array's length and reads past the end of the short
// one, into the marker array allocated after it. The runtime in game/bin/dotnet's JIT never merges trees over two loads
// of a field (patch 0021). On a stock runtime, and one with only the bounds check part of that patch, this reads the
// marker within 0.8 s of a cold start on 4 pairs, so the PR run races 4 s.
[TestClass]
[DoNotParallelize]
public class SpanAddressCseRaceTest
{
	const string Source = """
		using System;
		using System.Runtime.CompilerServices;
		using System.Threading;

		public static class Probe
		{
			const int Sentinel = 0x5A5A5A5A;
			const int LongFill = 0x01010101;

			public static volatile bool Stop;
			public static volatile int Found;

			// Iterations of each side, added when a loop ends, so a race that showed nothing shows that too
			public static long Loops, Swaps;

			public sealed class Holder { public int[] A = new int[2]; }

			public sealed class Race
			{
				public readonly Holder H = new Holder();
				public volatile int[] Short = new int[2];
				public int[] Marker;
			}

			// A span over x, x stored into the field, a span over a reload of the field: b[7] has to be read from
			// whichever array b was checked against
			[MethodImpl( MethodImplOptions.NoInlining )]
			static int StoreThenReload( Holder h, int[] x, int k )
			{
				Span<int> a = x.AsSpan( k, 1 );
				h.A = x;
				Span<int> b = h.A.AsSpan( k, 8 );
				return a[0] + b[7];
			}

			public static void Victim( Race race )
			{
				long loops = 0;
				int[] x = null, marker = null;
				while ( !Stop )
				{
					// A short array the swapper publishes, with the sentinel right after it
					if ( (loops++ & 1023) == 0 )
					{
						x = new int[2];
						marker = new int[16];
						marker.AsSpan().Fill( Sentinel );
						race.Marker = marker;
						race.Short = x;
					}

					try
					{
						var r = StoreThenReload( race.H, x, 1 );
						if ( r == Sentinel || r == Sentinel + LongFill )
							Found = r;
					}
					catch ( ArgumentOutOfRangeException ) { } // a span over the short array, checked against its length
				}
				Interlocked.Add( ref Loops, loops );
			}

			public static void Swapper( Race race )
			{
				long swaps = 0;
				var longArray = new int[64];
				Array.Fill( longArray, LongFill );
				while ( !Stop )
				{
					swaps++;
					race.H.A = race.Short;
					race.H.A = longArray;
					// A pause, so the victim isn't starved of the field's cache line
					for ( var i = 0; i < 16; i++ ) _ = race.Short;
				}
				Interlocked.Add( ref Swaps, swaps );
			}
		}
		""";

	static LoadContext context;
	static PackageLoad load;
	static Type probe => load.Assembly.GetType( "Probe" );

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.spanaddresscserace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		load = new PackageLoad( context, stream.ToArray() );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	static string Runtime => typeof( object ).Assembly.Location;

	static int Pairs => Math.Clamp( Environment.ProcessorCount / 2, 1, 4 );
	static readonly TimeSpan RaceTime = TimeSpan.FromSeconds( 4 );
	static readonly TimeSpan LongRaceTime = TimeSpan.FromSeconds( 20 );
	const long MinimumIterations = 1000;

	[TestMethod]
	public void RaceSource_Is_Allowed()
	{
		var result = CodeAccessGate.Verify( Source );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		Assert.AreEqual( 0, result.Denied.Count, $"The race must compile as package code: {result}" );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void SpanOverAReloadRacingASwap_NeverReadsOutsideTheArray() => Race( RaceTime );

	[TestMethod]
	[TestCategory( "Slow" )]
	[Timeout( 60_000 )]
	public void SpanOverAReloadRacingASwap_NeverReadsOutsideTheArray_Long() => Race( LongRaceTime );

	static void Race( TimeSpan time )
	{
		var stop = probe.GetField( "Stop" );
		var found = probe.GetField( "Found" );
		stop.SetValue( null, false );
		found.SetValue( null, 0 );
		probe.GetField( "Loops" ).SetValue( null, 0L );
		probe.GetField( "Swaps" ).SetValue( null, 0L );

		Exception failure = null;
		var raceType = probe.GetNestedType( "Race" );
		var threads = new Thread[Pairs * 2];
		for ( int i = 0; i < threads.Length; i += 2 )
		{
			var race = Activator.CreateInstance( raceType );
			threads[i] = new Thread( () =>
			{
				try { probe.GetMethod( "Victim" ).Invoke( null, [race] ); }
				catch ( Exception e ) { failure ??= e; }
			} )
			{ IsBackground = true };
			threads[i + 1] = new Thread( () =>
			{
				try { probe.GetMethod( "Swapper" ).Invoke( null, [race] ); }
				catch ( Exception e ) { failure ??= e; }
			} )
			{ IsBackground = true };
		}

		foreach ( var thread in threads )
			thread.Start();

		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( timer.Elapsed < time && (int)found.GetValue( null ) == 0 && failure is null )
			Thread.Sleep( 5 );

		stop.SetValue( null, true );
		foreach ( var thread in threads )
			thread.Join();

		Assert.IsNull( failure, $"The race threw instead of finishing, on {Runtime}: {failure}" );
		var observed = (int)found.GetValue( null );
		Assert.AreEqual( 0, observed, $"A span over a reload of a field read 0x{observed:X} from past the end of the array it was checked against, on {Runtime}" );

		// Both sides ran, or the race shows nothing
		var loops = (long)probe.GetField( "Loops" ).GetValue( null );
		var swaps = (long)probe.GetField( "Swaps" ).GetValue( null );
		Assert.IsTrue( loops >= MinimumIterations && swaps >= MinimumIterations, $"Victim ran {loops} times and Swapper {swaps} times in {time.TotalSeconds} s, too few to race" );
	}
}
