using System;
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// A jagged array char[][] reached through a local/parameter, walked with a nested a[i][j] loop, is a loop-cloning
// candidate. The stock JIT's cloned fast path checks a[i].Length once in its guard, then reloads a[i] from the heap
// every iteration and accesses it with no further bounds check. Another thread that stores a shorter array into a[i]
// (a plain array-element store, fully allowed to package code) makes the fast loop read or write past the end of
// the short array: the read loop returns a value from the canary object allocated after the short array, and the
// write loop stores into it. The runtime in game/bin/dotnet's cloned loop indexes the inner array it checked
// (patch 0025), so it reads and writes only that array.
[TestClass]
[DoNotParallelize]
public class JaggedLoopCloneRaceTest
{
	const string Source = """
		using System;
		using System.Runtime.CompilerServices;
		using System.Threading;
		using System.Threading.Tasks;
		using Sandbox;

		public static class Probe
		{
			public static volatile bool Stop;

			public sealed class Holder { public char[][] J = new[] { new char[200] }; }

			// a and i are locals (parameters), so a[i][j] is a loop-cloning candidate (a constant index such as
			// a[0][j] is not). The clone checks a[i].Length once; the fast loop reloads a[i] each iteration (the
			// Read call clobbers it) and reads with no check.
			[MethodImpl( MethodImplOptions.NoInlining )]
			static int Walk( char[][] a, int i, int n )
			{
				int found = 0;
				for ( int j = 0; j < n; j++ )
				{
					char c = a[i][j];
					Read( c );
					// The short array holds 'S' and the long one 'L'. A 'C' (or any other value) means the loop
					// read past the end of a short array into the canary allocated right after it.
					if ( c != 'S' && c != 'L' && c != '\0' )
						found = c;
				}
				return found;
			}

			static char s_sink;
			[MethodImpl( MethodImplOptions.NoInlining )]
			static void Read( char c ) { s_sink = c; }

			// Iterations of each side, added when a loop ends, so a race that showed nothing shows that too
			public static long Loops, Swaps;

			[MethodImpl( MethodImplOptions.NoOptimization )]
			public static void WalkLoop( Holder h )
			{
				long loops = 0;
				while ( !Stop )
				{
					loops++;
					try
					{
						int f = Walk( h.J, 0, 100 );
						if ( f != 0 )
							s_foreign = f;
					}
					catch ( IndexOutOfRangeException ) { }
					if ( s_foreign != 0 ) break;
				}
				Interlocked.Add( ref Loops, loops );
			}

			public static volatile int s_foreign;

			public static char[] Swap( Holder h )
			{
				long swaps = 0;
				try { return SwapUntilStopped( h, ref swaps ); }
				finally { Interlocked.Add( ref Swaps, swaps ); }
			}

			static char[] SwapUntilStopped( Holder h, ref long swaps )
			{
				while ( !Stop )
				{
					swaps++;
					var small = new char[33];
					var canary = new char[64];
					Array.Fill( small, 'S' );
					Array.Fill( canary, 'C' );
					h.J[0] = small;
					h.J[0] = Fill( new char[200] );
					if ( s_foreign != 0 )
						return canary;
				}
				return null;
			}

			static char[] Fill( char[] a ) { Array.Fill( a, 'L' ); return a; }

			// Single-threaded: the loop body itself replaces a[i] with a 4-element array after iteration 3, so the
			// next iteration must throw IndexOutOfRangeException. A fast loop that kept the bound it checked
			// before the loop writes past the short array instead, into the canary allocated right after it.
			static char[][] s_outer;
			static char[] s_short, s_canary;

			[MethodImpl( MethodImplOptions.NoInlining )]
			static void Replace( int j )
			{
				if ( j == 3 )
					s_outer[0] = s_short;
			}

			[MethodImpl( MethodImplOptions.NoInlining )]
			static void Fill( char[][] a, int i, int n )
			{
				for ( int j = 0; j < n; j++ )
				{
					a[i][j] = 'W';
					Replace( j );
				}
			}

			// Returns null if the loop threw IndexOutOfRangeException and left the canary alone, else what went wrong.
			public static string ReplaceInsideLoop()
			{
				for ( int round = 0; round < 3; round++ )
				{
					var a = new[] { new char[100] };
					s_outer = a;
					s_short = new char[4];
					s_canary = new char[64];
					Array.Fill( s_canary, 'C' );
					try
					{
						Fill( a, 0, 40 );
						return $"round {round}: no IndexOutOfRangeException";
					}
					catch ( IndexOutOfRangeException ) { }
					if ( Array.IndexOf( s_canary, 'W' ) >= 0 || s_canary.Length != 64 )
						return $"round {round}: wrote past the end of the array";
				}
				return null;
			}

			public static Task Run( Holder h ) => GameTask.WhenAll(
				GameTask.RunInThreadAsync( () => WalkLoop( h ) ),
				GameTask.RunInThreadAsync( () => { Swap( h ); } ) );
		}
		""";

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.jaggedloopclonerace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	static string Runtime => typeof( object ).Assembly.Location;

	// As in StringBuilderRaceTest: the stock JIT reads outside the array within 0.8 s of a cold start on 1, 2 or 4 pairs,
	// so the PR run races 4 s and the Slow run longer, for code that takes longer to tier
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
	public void JaggedLoopReplacingItsOwnArray_ThrowsInsteadOfWritingPastIt()
	{
		var problem = (string)probe.GetMethod( "ReplaceInsideLoop" ).Invoke( null, null );
		Assert.IsNull( problem, $"A jagged a[i][j] loop that replaces a[i] with a shorter array, on {Runtime}: {problem}" );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void JaggedLoopCloneRacingASwap_NeverReadsOutsideTheArray() => JaggedLoopCloneRacingASwap( RaceTime );

	[TestMethod]
	[TestCategory( "Slow" )]
	[Timeout( 60_000 )]
	public void JaggedLoopCloneRacingASwap_NeverReadsOutsideTheArray_Long() => JaggedLoopCloneRacingASwap( LongRaceTime );

	static void JaggedLoopCloneRacingASwap( TimeSpan time )
	{
		var stop = probe.GetField( "Stop" );
		var foreign = probe.GetField( "s_foreign" );
		stop.SetValue( null, false );
		foreign.SetValue( null, 0 );
		probe.GetField( "Loops" ).SetValue( null, 0L );
		probe.GetField( "Swaps" ).SetValue( null, 0L );

		int observed = 0;
		Exception failure = null;
		using var found = new ManualResetEventSlim();

		var threads = new Thread[Pairs * 2];
		var nested = probe.GetNestedType( "Holder" );
		for ( int i = 0; i < threads.Length; i += 2 )
		{
			var h = Activator.CreateInstance( nested );
			threads[i] = new Thread( () =>
			{
				try { probe.GetMethod( "WalkLoop" ).Invoke( null, [h] ); }
				catch ( Exception e ) { failure ??= e; }
			} )
			{ IsBackground = true };
			threads[i + 1] = new Thread( () =>
			{
				try
				{
					probe.GetMethod( "Swap" ).Invoke( null, [h] );
					int f = (int)foreign.GetValue( null );
					if ( f != 0 ) { observed = f; found.Set(); }
				}
				catch ( Exception e ) { failure ??= e; found.Set(); }
			} )
			{ IsBackground = true };
		}

		foreach ( var thread in threads )
			thread.Start();

		found.Wait( time );
		stop.SetValue( null, true );
		foreach ( var thread in threads )
			thread.Join();

		Assert.IsNull( failure, $"The race threw instead of finishing, on {Runtime}: {failure}" );
		Assert.AreEqual( 0, observed, $"A jagged a[i][j] loop read a value (0x{observed:X}) from outside the array it indexed, on {Runtime}" );

		// Both sides ran, or the race shows nothing
		var loops = (long)probe.GetField( "Loops" ).GetValue( null );
		var swaps = (long)probe.GetField( "Swaps" ).GetValue( null );
		Assert.IsTrue( loops >= MinimumIterations && swaps >= MinimumIterations, $"WalkLoop ran {loops} times and Swap {swaps} times in {time.TotalSeconds} s, too few to race" );
	}
}
