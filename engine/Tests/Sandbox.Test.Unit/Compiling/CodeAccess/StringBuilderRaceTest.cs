using System;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code racing Insert against Capacity on one StringBuilder, loaded the way the engine loads a package.
// The Tier1 code for Insert (MakeRoom's shift loop inlined) loads m_ChunkChars once for the store and once for
// the read, and checks the store index against the length of the array it reads from. When Capacity swaps a
// shorter array in between, the store lands past the end of the shorter one: in the object allocated after it.
// Plain package code with the same shape, and two related ones, hits the same JIT behaviour without StringBuilder.
// Each test races several pairs of threads at once when there are cores for them, which makes a hit more likely.
[TestClass]
[DoNotParallelize]
public class StringBuilderRaceTest
{
	const string Source = """
		using System;
		using System.Runtime.CompilerServices;
		using System.Text;
		using System.Threading;
		using System.Threading.Tasks;
		using Sandbox;

		public static class Probe
		{
			// Insert( 0, Payload ) moves the char at index i to i + 48, which in a 33-char chunk is element i of the
			// char[] allocated after it. A larger shift reaches that array's Length instead.
			static readonly string Payload = new string( 'Z', 48 );

			public static volatile bool Stop;

			// Iterations of each side, added when a loop ends, so a race that showed nothing shows that too
			public static long Loops, Swaps;

			// Not optimized itself, so Insert stays a call: the shape any larger caller gets
			[MethodImpl( MethodImplOptions.NoOptimization )]
			public static void Insert( StringBuilder sb )
			{
				long loops = 0;
				while ( !Stop )
				{
					loops++;
					try { sb.Length = 32; sb.Insert( 0, Payload ); }
					catch ( Exception ) { }
				}
				Interlocked.Add( ref Loops, loops );
			}

			public static char[] Swap( StringBuilder sb )
			{
				long swaps = 0;
				try { return SwapUntilStopped( sb, ref swaps ); }
				finally { Interlocked.Add( ref Swaps, swaps ); }
			}

			static char[] SwapUntilStopped( StringBuilder sb, ref long swaps )
			{
				while ( !Stop )
				{
					swaps++;
					char[] victim;
					try
					{
						sb.Capacity = 33;
						victim = new char[64];
						sb.Capacity = 200;
					}
					catch ( Exception ) { continue; }

					if ( victim.Length != 64 || Array.IndexOf( victim, 'Z' ) >= 0 )
						return victim;
				}
				return null;
			}

			// The same shape without StringBuilder
			public sealed class Holder { public char[] A = new char[200]; public int Len = 32; public int Count = 40; }

			static void Shift( Holder h, int count )
			{
				if ( h.Len <= 32 && h.A.Length - h.Len >= count )
				{
					for ( int i = h.Len; i > 0; )
					{
						--i;
						h.A[i + count] = h.A[i];
					}
				}
			}

			// Other shapes that store through one load of h.A, checked against the length of another
			static void CopyUp( Holder h, int count )
			{
				if ( h.Count == -1 ) return;
				if ( h.A.Length >= count + 32 )
				{
					for ( int i = 0; i < 32; i++ )
						h.A[i + count] = h.A[i];
				}
			}

			static void StoreAfterCheck( Holder h, int k )
			{
				if ( h.Count == -1 ) return;
				if ( k < h.A.Length )
				{
					for ( int i = 0; i < 4; i++ )
						h.A[k + i] = 'Z';
				}
			}

			[MethodImpl( MethodImplOptions.NoOptimization )]
			public static void ShiftLoop( Holder h )
			{
				long loops = 0;
				while ( !Stop )
				{
					loops++;
					try
					{
						h.Len = 32;
						for ( int i = 0; i < 32; i++ ) h.A[i] = 'Z';
						Shift( h, 48 );
					}
					catch ( Exception ) { }

					try { CopyUp( h, 48 ); }
					catch ( Exception ) { }

					try { StoreAfterCheck( h, 50 ); }
					catch ( Exception ) { }
				}
				Interlocked.Add( ref Loops, loops );
			}

			public static char[] SwapField( Holder h )
			{
				long swaps = 0;
				try { return SwapFieldUntilStopped( h, ref swaps ); }
				finally { Interlocked.Add( ref Swaps, swaps ); }
			}

			static char[] SwapFieldUntilStopped( Holder h, ref long swaps )
			{
				while ( !Stop )
				{
					swaps++;
					var small = new char[33];
					var victim = new char[64];
					h.A = small;
					h.A = new char[200];
					if ( victim.Length != 64 || Array.IndexOf( victim, 'Z' ) >= 0 )
						return victim;
				}
				return null;
			}

			// How a package runs them on two threads
			public static Task Run( StringBuilder sb ) => GameTask.WhenAll( GameTask.RunInThreadAsync( () => Insert( sb ) ), GameTask.RunInThreadAsync( () => Swap( sb ) ) );
			public static Task RunField( Holder h ) => GameTask.WhenAll( GameTask.RunInThreadAsync( () => ShiftLoop( h ) ), GameTask.RunInThreadAsync( () => SwapField( h ) ) );
		}
		""";

	static LoadContext context;
	static PackageLoad load;
	static Type probe => load.Assembly.GetType( "Probe" );

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.stringbuilderrace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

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

	[TestMethod]
	public void RaceSource_Is_Allowed()
	{
		var result = CodeAccessGate.Verify( Source );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		Assert.AreEqual( 0, result.Denied.Count, $"The race must compile as package code: {result}" );
	}

	// Racing pairs to run at once, and how long each test races. On a stock runtime each race here writes outside its
	// array within 1.3 s of a cold start, tiering included, with 1, 2 or 4 pairs, so the PR run races 4 s. Some
	// configurations take longer to produce the code that races (PGO), which the Slow run's longer race covers. The
	// time isn't divided by the number of pairs.
	static int Pairs => Math.Clamp( Environment.ProcessorCount / 2, 1, 4 );
	static readonly TimeSpan RaceTime = TimeSpan.FromSeconds( 4 );
	static readonly TimeSpan LongRaceTime = TimeSpan.FromSeconds( 20 );

	// Each side of a race that showed nothing has to have run at least this many times
	const long MinimumIterations = 1000;

	// Runs the package's two loops on two threads per target, for Pairs targets at once, until a victim is
	// written or the time is up
	static char[] Race( string loop, string swap, Func<object> target, TimeSpan time )
	{
		var stop = probe.GetField( "Stop" );
		stop.SetValue( null, false );
		probe.GetField( "Loops" ).SetValue( null, 0L );
		probe.GetField( "Swaps" ).SetValue( null, 0L );
		char[] victim = null;
		Exception failure = null;
		using var found = new ManualResetEventSlim();

		var threads = new Thread[Pairs * 2];
		for ( int i = 0; i < threads.Length; i += 2 )
		{
			var t = target();
			threads[i] = new Thread( () =>
			{
				try { probe.GetMethod( loop ).Invoke( null, [t] ); }
				catch ( Exception e ) { failure ??= e; }
			} )
			{ IsBackground = true };
			threads[i + 1] = new Thread( () =>
			{
				try
				{
					var v = (char[])probe.GetMethod( swap ).Invoke( null, [t] );
					if ( v is not null )
					{
						victim ??= v;
						found.Set();
					}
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

		// Both sides ran, or a race without a victim shows nothing
		var loops = (long)probe.GetField( "Loops" ).GetValue( null );
		var swaps = (long)probe.GetField( "Swaps" ).GetValue( null );
		if ( victim is null )
			Assert.IsTrue( loops >= MinimumIterations && swaps >= MinimumIterations, $"{loop} ran {loops} times and {swap} {swaps} times in {time.TotalSeconds} s, too few to race" );

		return victim;
	}

	static string Runtime => typeof( object ).Assembly.Location;

	static string Describe( char[] victim ) => victim is null ? "" : victim.Length != 64 ? $"its Length is now {victim.Length}" : $"'Z' at index {Array.IndexOf( victim, 'Z' )}";

	static void InsertRacingCapacity( TimeSpan time )
	{
		var victim = Race( "Insert", "Swap", () => new StringBuilder( new string( 'Z', 32 ), 200 ), time );

		Assert.IsNull( victim, $"Insert wrote into a char[64] allocated after the builder's chunk ({Describe( victim )}), on {Runtime}" );
	}

	static void FieldArrayShiftRacingASwap( TimeSpan time )
	{
		var victim = Race( "ShiftLoop", "SwapField", () => Activator.CreateInstance( probe.GetNestedType( "Holder" ) ), time );

		Assert.IsNull( victim, $"A store through h.A wrote into a char[64] allocated after h.A ({Describe( victim )}), on {Runtime}" );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void InsertRacingCapacity_NeverWritesOutsideTheChunk() => InsertRacingCapacity( RaceTime );

	[TestMethod]
	[Timeout( 60_000 )]
	public void FieldArrayShiftRacingASwap_NeverWritesOutsideTheArray() => FieldArrayShiftRacingASwap( RaceTime );

	[TestMethod]
	[TestCategory( "Slow" )]
	[Timeout( 60_000 )]
	public void InsertRacingCapacity_NeverWritesOutsideTheChunk_Long() => InsertRacingCapacity( LongRaceTime );

	[TestMethod]
	[TestCategory( "Slow" )]
	[Timeout( 60_000 )]
	public void FieldArrayShiftRacingASwap_NeverWritesOutsideTheArray_Long() => FieldArrayShiftRacingASwap( LongRaceTime );
}
