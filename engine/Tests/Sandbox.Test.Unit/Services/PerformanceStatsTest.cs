using Borealis.Vulkan;
using Sandbox.Diagnostics;
using System.Collections.Generic;
using System.Text.Json;

namespace ServicesTests;

/// <summary>
/// Exercises the performance samples sent with activity heartbeats.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PerformanceStatsTest
{
	[TestMethod]
	public void GpuMemoryKeepsLatestBreakdownAndIndependentPeaks()
	{
		const long mib = 1024 * 1024;
		var samples = new GpuMemorySamples();
		var bytes = new long[(int)MemoryCategory.Count];
		bytes[(int)MemoryCategory.Shadows] = 40 * mib;
		var heap = new MemoryHeapBudget { DeviceLocal = true, Usage = 150 * mib, Budget = 100 * mib, Used = 40 * mib };
		samples.Add( heap, bytes, 0, true, false );
		bytes[(int)MemoryCategory.Shadows] = 0;
		bytes[(int)MemoryCategory.Indices] = 64 * mib;
		samples.Add( heap with { Usage = 180 * mib, Budget = 200 * mib, Reserved = 100 * mib, Used = 64 * mib, CachedEmpty = 32 * mib }, bytes, 3 * mib, true, false );

		var report = samples.Flip( true );
		Assert.IsNull( samples.Flip( true ) );
		samples.Add( heap, new long[bytes.Length], 0, false, true );
		var json = JsonSerializer.SerializeToElement( report );
		Assert.AreEqual( 2, json.GetProperty( "Samples" ).GetInt32() );
		Assert.AreEqual( 1, json.GetProperty( "OverBudgetSamples" ).GetInt32() );
		Assert.AreEqual( 180.0, json.GetProperty( "PeakUsedMiB" ).GetDouble() );
		Assert.AreEqual( 150.0, json.GetProperty( "PeakBudgetPercent" ).GetDouble() );
		Assert.AreEqual( 90.0, json.GetProperty( "BudgetPercent" ).GetDouble() );
		Assert.AreEqual( 4.0, json.GetProperty( "LiveSlackMiB" ).GetDouble() );
		Assert.AreEqual( 3.0, json.GetProperty( "SystemFallbackMiB" ).GetDouble() );
		var breakdown = json.GetProperty( "ByCategoryMiB" );
		Assert.AreEqual( 64.0, breakdown.GetProperty( "Indices" ).GetDouble() );
		Assert.IsFalse( breakdown.TryGetProperty( "Shadows", out _ ) );
	}

	[TestMethod]
	public void GpuMemoryClearsOnOptOutAndHandlesUnknownBudgets()
	{
		var samples = new GpuMemorySamples();
		var heap = new MemoryHeapBudget { DeviceLocal = true, Usage = 1024 * 1024 };
		var bytes = new long[(int)MemoryCategory.Count];
		samples.Add( heap, bytes, 0, true, false );
		Assert.IsNull( samples.Flip( false ) );
		Assert.IsNull( samples.Flip( true ) );
		samples.Add( heap, bytes, 0, true, false );
		samples.Update( 1, false, 0 );
		Assert.IsNull( samples.Flip( true ) );
		samples.Add( heap, bytes, 0, true, false );
		Assert.IsNull( samples.Flip( true, 123 ), "A queued heartbeat must not report the next map's samples" );
		samples.Add( heap, bytes, 0, false, true );
		var json = JsonSerializer.SerializeToElement( samples.Flip( true ) );
		Assert.IsFalse( json.GetProperty( "DriverReported" ).GetBoolean() );
		Assert.IsTrue( json.GetProperty( "Integrated" ).GetBoolean() );
		Assert.AreEqual( JsonValueKind.Null, json.GetProperty( "BudgetPercent" ).ValueKind );
		Assert.AreEqual( JsonValueKind.Null, json.GetProperty( "PeakBudgetPercent" ).ValueKind );
	}

	/// <summary>
	/// Every submitted batch belongs to exactly one heartbeat, including when a snapshot races with a writer.
	/// </summary>
	[TestMethod]
	public void ConcurrentSnapshotsPreserveSamples()
	{
		const int samplesPerWriter = 50_000;
		var snapshots = new List<object>();

		static void Collect( double value )
		{
			for ( int i = 0; i < samplesPerWriter; i++ )
			{
				Api.Performance.CollectStats( [("First", value), ("Second", value)] );
			}
		}

		Api.Performance.Flip();
		Parallel.Invoke( () => Collect( 1 ), () => Collect( 3 ), () =>
		{
			for ( int i = 0; i < 64; i++ )
			{
				snapshots.Add( Api.Performance.Flip() );
			}
		} );
		snapshots.Add( Api.Performance.Flip() );

		int count = 0;
		double sum = 0;

		foreach ( var snapshot in snapshots )
		{
			var stats = JsonSerializer.SerializeToElement( snapshot ).GetProperty( "Stats" );
			var hasFirst = stats.TryGetProperty( "First", out var first );
			Assert.AreEqual( hasFirst, stats.TryGetProperty( "Second", out var second ) );
			if ( !hasFirst ) continue;

			var batchCount = first.GetProperty( "Cnt" ).GetInt32();
			var batchSum = first.GetProperty( "Sum" ).GetDouble();
			Assert.AreEqual( batchCount, second.GetProperty( "Cnt" ).GetInt32() );
			Assert.AreEqual( batchSum, second.GetProperty( "Sum" ).GetDouble() );

			count += batchCount;
			sum += batchSum;
		}

		Assert.AreEqual( samplesPerWriter * 2, count );
		Assert.AreEqual( samplesPerWriter * 4.0, sum );
	}
}
