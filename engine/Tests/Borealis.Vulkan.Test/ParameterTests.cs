using Borealis.Backend;
using Sandbox;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// Shader parameters on Borealis.Vulkan (<see cref="BackendParameters"/>), which recording threads read without a lock while
/// they're written.
/// </summary>
[TestClass]
public class ParameterTests
{
	/// <summary>
	/// Readers on other threads, while parameters are cleared, set again and grown over and over, only ever find a value
	/// that was set for the name they asked for, or nothing; and with nothing set here, the parent's.
	/// </summary>
	[TestMethod]
	public void ReadsWhileWrittenFindOnlyWhatWasSet()
	{
		const uint names = 96;
		var parent = new BackendParameters();
		parent.Set( new StringToken( 1000u ), 7 );
		var parameters = new BackendParameters { Parent = parent };

		var stop = 0;
		var wrong = 0;
		var found = 0L;
		var passes = 0L;
		var readers = new Task[3];
		for ( int r = 0; r < readers.Length; r++ )
		{
			readers[r] = Task.Run( () =>
			{
				while ( Volatile.Read( ref stop ) == 0 )
				{
					for ( uint name = 0; name < names; name++ )
					{
						if ( parameters.Get( new StringToken( name ) ) is int value )
						{
							if ( (uint)value >> 16 != name ) Interlocked.Increment( ref wrong );
							Interlocked.Increment( ref found );
						}

						if ( parameters.GetCombo( new StringToken( name ) ) is int combo && combo != (int)(name % 7) ) Interlocked.Increment( ref wrong );
					}

					if ( parameters.Get( new StringToken( 1000u ) ) is not 7 ) Interlocked.Increment( ref wrong );
					Interlocked.Increment( ref passes );
				}
			} );
		}

		// The readers start on the thread pool, which a loaded machine (a CI runner's test processes beside Lavapipe) can give
		// them only after a fixed number of rounds is over: written until they've each read through the names a few times too
		var clock = System.Diagnostics.Stopwatch.StartNew();
		for ( int round = 0; round < 3000 || (Interlocked.Read( ref passes ) < readers.Length * 20 && clock.Elapsed < TimeSpan.FromSeconds( 60 )); round++ )
		{
			parameters.Clear();
			var count = (uint)(round % (int)names) + 1;
			for ( uint name = 0; name < count; name++ )
			{
				parameters.Set( new StringToken( name ), (int)(name << 16 | (uint)round & 0xFFFF) );
				parameters.SetCombo( new StringToken( name ), (int)(name % 7) );
			}
		}

		Volatile.Write( ref stop, 1 );
		Task.WaitAll( readers );

		Assert.AreEqual( 0, wrong, "values read were set for the name read" );
		Assert.IsTrue( found > 0, $"readers found values ({passes} passes through the names)" );
	}

	/// <summary>
	/// Attributes that differ only in their lightmap or light probe volume constants, which GPU-driven passes read per draw,
	/// share a bucket key; ones that differ in anything else don't.
	/// </summary>
	[TestMethod]
	public void BucketKeysLeaveOutWhatIsReadPerDraw()
	{
		static BackendParameters Make( byte baked, byte probe, float tint = 1.0f )
		{
			var parameters = new BackendParameters();
			parameters.Set( new StringToken( "g_vColorTint" ), tint );
			parameters.SetData( new StringToken( "BakedLightingConstantBuffer_t" ), new System.Numerics.Vector4( baked, 0, 0, 0 ) );
			parameters.SetData( new StringToken( "PerBatchLightProbeVolumeConstantBuffer_t" ), new System.Numerics.Vector4( probe, 0, 0, 0 ) );
			return parameters;
		}

		var a = Make( 1, 1 );

		Assert.AreEqual( a.LightingFreeKey, Make( 2, 1 ).LightingFreeKey, "another lightmap" );
		Assert.AreEqual( a.LightingFreeKey, Make( 1, 2 ).LightingFreeKey, "another probe volume" );
		Assert.AreNotEqual( a.LightingFreeKey, Make( 1, 1, 0.5f ).LightingFreeKey, "another tint" );
	}

	/// <summary>
	/// Setting the same value again leaves the parameters' version alone; a value that changes every frame, cleared or not,
	/// reads back as set and, once each name has been set a few times, allocates nothing.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void ValuesSetEveryFrameAllocateNothing()
	{
		var parameters = new BackendParameters();
		var (time, color, count, view, flag) = (new StringToken( "g_flTime" ), new StringToken( "g_vColor" ), new StringToken( "g_nCount" ), new StringToken( "g_matView" ), new StringToken( "g_bFlag" ));

		void Frame( int frame, bool clear )
		{
			if ( clear ) parameters.Clear();
			parameters.Set( time, frame * 0.5f );
			parameters.Set( color, new Vector4( frame, 1, 2, 3 ) );
			parameters.Set( count, 1000 + frame );
			parameters.Set( view, Matrix.CreateTranslation( new Vector3( frame, 0, 0 ) ) );
			parameters.Set( flag, frame % 2 == 0 );
			parameters.SetCombo( count, frame % 3 );
		}

		Frame( 0, false );
		var version = parameters.Version;
		Frame( 0, false );
		Assert.AreEqual( version, parameters.Version, "the same values again change nothing" );

		for ( int frame = 1; frame < 8; frame++ ) Frame( frame, frame % 2 == 0 );

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( int frame = 8; frame < 64; frame++ ) Frame( frame, frame % 2 == 0 );
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.AreEqual( 63 * 0.5f, parameters.Get( time ) );
		Assert.AreEqual( new Vector4( 63, 1, 2, 3 ), parameters.Get( color ) );
		Assert.AreEqual( 1063, parameters.Get( count ) );
		Assert.AreEqual( Matrix.CreateTranslation( new Vector3( 63, 0, 0 ) ), parameters.Get( view ) );
		Assert.AreEqual( false, parameters.Get( flag ) );
		Assert.AreEqual( 0, parameters.GetCombo( count ) );
		Assert.AreEqual( 0, allocated, $"setting changed values every frame allocated {allocated} B" );
	}

	/// <summary>
	/// A set's version is new after every edit, here or in a parent, and when it takes another parent; never one it had
	/// before, so what's kept by version (bound sets, layers, keys) is never taken for another state. Counting edits here and
	/// above and adding them up gave one edit here the number of another above.
	/// </summary>
	[TestMethod]
	public void VersionsNeverRepeat()
	{
		var name = new StringToken( 2000u );
		var a = new BackendParameters();
		var b = new BackendParameters();
		var child = new BackendParameters { Parent = a };
		var sibling = new BackendParameters { Parent = a };
		var seen = new System.Collections.Generic.HashSet<int>();
		void Saw( string what ) => Assert.IsTrue( seen.Add( child.Version ), $"{what}: {child.Version} again" );

		Saw( "made" );
		a.Set( name, 1 );
		Saw( "its parent set" );
		a.Set( name, 2 );
		Saw( "its parent set again" );
		Assert.AreNotEqual( child.Version, sibling.Version, "two sets in different states" );

		var unchanged = child.Version;
		a.Set( name, 2 );
		Assert.AreEqual( unchanged, child.Version, "the same value again changes nothing" );

		child.Parent = b;
		Saw( "another parent" );
		for ( int i = 0; i < 100; i++ )
		{
			child.Set( name, 10 + i );
			Saw( $"set {i}" );
		}

		child.Parent = a;
		Saw( "back to the first parent" );
	}

	/// <summary>
	/// What a merge copies into another set is its own: the source written again after the merge (its next value written into
	/// the box it held before, or, pooled, into the box it holds) leaves what was merged as it was merged.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MergedValuesStayAsMergedWhenTheSourceIsWritten( bool pooled )
	{
		var (number, vector, bytes) = (new StringToken( 3000u ), new StringToken( 3001u ), new StringToken( 3002u ));
		var source = new BackendParameters();
		if ( pooled ) source.Recycle();
		source.Set( number, 1000 );
		source.Set( vector, new Vector4( 1, 2, 3, 4 ) );
		source.SetData( bytes, new System.Numerics.Vector4( 5, 6, 7, 8 ) );

		var into = new BackendParameters();
		source.MergeTo( into );
		for ( int i = 1; i <= 3; i++ )
		{
			source.Set( number, 1000 + i );
			source.Set( vector, new Vector4( i, i, i, i ) );
			source.SetData( bytes, new System.Numerics.Vector4( i, i, i, i ) );
		}

		Assert.AreEqual( 1000, into.Get( number ) );
		Assert.AreEqual( new Vector4( 1, 2, 3, 4 ), into.Get( vector ) );
		CollectionAssert.AreEqual( new float[] { 5, 6, 7, 8 }, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( (byte[])into.Get( bytes ) ).ToArray() );
		Assert.AreEqual( 1003, source.Get( number ) );
	}

	/// <summary>
	/// A pooled set merged from and then recycled, its names set again for its next user (into the boxes and bytes it kept),
	/// leaves what was merged from it as it was merged.
	/// </summary>
	[TestMethod]
	public void MergedValuesStayAsMergedWhenTheSourceIsRecycled()
	{
		var (number, matrix, bytes) = (new StringToken( 3100u ), new StringToken( 3101u ), new StringToken( 3102u ));
		var source = new BackendParameters();
		source.Recycle();
		source.Set( number, 0.5f );
		source.Set( matrix, Matrix.CreateTranslation( new Vector3( 1, 2, 3 ) ) );
		source.SetData( bytes, new System.Numerics.Vector4( 5, 6, 7, 8 ) );

		var into = new BackendParameters();
		source.MergeTo( into );
		for ( int i = 1; i <= 3; i++ )
		{
			source.Recycle();
			source.Set( number, 0.5f + i );
			source.Set( matrix, Matrix.CreateTranslation( new Vector3( i, i, i ) ) );
			source.SetData( bytes, new System.Numerics.Vector4( i, i, i, i ) );
		}

		Assert.AreEqual( 0.5f, into.Get( number ) );
		Assert.AreEqual( Matrix.CreateTranslation( new Vector3( 1, 2, 3 ) ), into.Get( matrix ) );
		CollectionAssert.AreEqual( new float[] { 5, 6, 7, 8 }, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( (byte[])into.Get( bytes ) ).ToArray() );
	}

	/// <summary>
	/// Two sets merged into each other at once, over and over on two threads (each merge holding both sets' locks), finish:
	/// the locks are taken in the same order whichever way a merge goes. Each ends with values from the other.
	/// </summary>
	[TestMethod]
	public void MergesBothWaysAtOnceFinish()
	{
		var (ofA, ofB) = (new StringToken( 3200u ), new StringToken( 3201u ));
		var a = new BackendParameters();
		var b = new BackendParameters();
		a.Set( ofA, 1000 );
		b.Set( ofB, new Vector4( 1, 2, 3, 4 ) );

		using var start = new Barrier( 2 );
		void Merge( BackendParameters from, BackendParameters into )
		{
			start.SignalAndWait();
			for ( int i = 0; i < 20000; i++ ) from.MergeTo( into );
		}

		var ab = Task.Run( () => Merge( a, b ) );
		var ba = Task.Run( () => Merge( b, a ) );
		Assert.IsTrue( Task.WaitAll( [ab, ba], TimeSpan.FromSeconds( 60 ) ), "both merges finished" );
		Assert.AreEqual( 1000, b.Get( ofA ) );
		Assert.AreEqual( new Vector4( 1, 2, 3, 4 ), a.Get( ofB ) );
	}
}
