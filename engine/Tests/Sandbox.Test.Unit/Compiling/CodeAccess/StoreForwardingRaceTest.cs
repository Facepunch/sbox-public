using System;
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code that stores a string[], typed as object[], into a field, tests the type of what it reads back, and makes a
// Span<object> over the array it stored, while another thread keeps storing an object[] to the field. The stock JIT
// gives a load of a heap location the value this thread last stored there, so the type test on the reload decides the
// Span's covariance check, and a plain object goes into the string[]. The runtime in game/bin/dotnet's JIT never assumes
// a field, static or heap array element still holds what this thread stored (patch 0021). On a stock runtime and the
// runtime before that change this stores the object within 0.7 s of a cold start on 4 pairs, so the PR run races 4 s.
// Detection reads the slot as object and compares its type in a method that isn't inlined; nothing is called on it.
[TestClass]
[DoNotParallelize]
public class StoreForwardingRaceTest
{
	const string Source = """
		using System;
		using System.Runtime.CompilerServices;
		using System.Threading;

		public static class Probe
		{
			public static volatile bool Stop;
			public static volatile bool Found;

			// Iterations of each side, added when a loop ends, so a race that showed nothing shows that too
			public static long Loops, Swaps;

			public sealed class Holder { public object[] A; }

			public sealed class Race
			{
				public readonly Holder H = new Holder();
				public readonly string[] Strings = new string[] { "s0", "s1" };
			}

			// x is a string[] passed as object[]: the Span over it must throw unless x really is an object[]
			[MethodImpl( MethodImplOptions.NoInlining )]
			static void TypeTestOnReload( Holder h, object[] x )
			{
				h.A = x;
				if ( h.A.GetType() == typeof( object[] ) )
				{
					Span<object> s = x;
					s[0] = new object();
				}
			}

			[MethodImpl( MethodImplOptions.NoInlining )]
			static bool IsNonString( object o ) => o != null && o.GetType() != typeof( string );

			public static void Victim( Race race )
			{
				long loops = 0;
				while ( !Stop )
				{
					loops++;
					try { TypeTestOnReload( race.H, race.Strings ); }
					catch ( ArrayTypeMismatchException ) { } // the Span over the string[] refused, as it must

					if ( IsNonString( race.Strings[0] ) )
					{
						race.Strings[0] = null;
						Found = true;
					}
				}
				Interlocked.Add( ref Loops, loops );
			}

			public static void Swapper( Race race )
			{
				long swaps = 0;
				var objects = new object[2];
				while ( !Stop )
				{
					swaps++;
					race.H.A = objects;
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
		var compilation = CSharpCompilation.Create( "package.storeforwardingrace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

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
	public void TypeTestOnAReloadRacingAStore_NeverPutsAnObjectInAStringArray() => Race( RaceTime );

	[TestMethod]
	[TestCategory( "Slow" )]
	[Timeout( 60_000 )]
	public void TypeTestOnAReloadRacingAStore_NeverPutsAnObjectInAStringArray_Long() => Race( LongRaceTime );

	static void Race( TimeSpan time )
	{
		var stop = probe.GetField( "Stop" );
		var found = probe.GetField( "Found" );
		stop.SetValue( null, false );
		found.SetValue( null, false );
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
		while ( timer.Elapsed < time && !(bool)found.GetValue( null ) && failure is null )
			Thread.Sleep( 5 );

		stop.SetValue( null, true );
		foreach ( var thread in threads )
			thread.Join();

		Assert.IsNull( failure, $"The race threw instead of finishing, on {Runtime}: {failure}" );
		Assert.IsFalse( (bool)found.GetValue( null ), $"A plain object went into a string[] through a Span whose covariance check a type test on a reload decided, on {Runtime}" );

		// Both sides ran, or the race shows nothing
		var loops = (long)probe.GetField( "Loops" ).GetValue( null );
		var swaps = (long)probe.GetField( "Swaps" ).GetValue( null );
		Assert.IsTrue( loops >= MinimumIterations && swaps >= MinimumIterations, $"Victim ran {loops} times and Swapper {swaps} times in {time.TotalSeconds} s, too few to race" );
	}
}
