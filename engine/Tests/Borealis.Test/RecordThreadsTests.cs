using Borealis;
using System;
using System.IO;
using System.Linq;

namespace BorealisTests;

/// <summary>
/// How many pool threads a frame records on: with SMT, fewer than the logical processors, so two workers don't share a core.
/// Six cores with SMT (bench-low's i9-9900K as set up) record on four; four cores on three; unknown cores, no SMT or many
/// cores as before.
/// </summary>
[TestClass]
public class RecordThreadsTests
{
	[TestMethod]
	[DataRow( 12, 6, 4 )]
	[DataRow( 16, 8, 6 )]
	[DataRow( 8, 4, 3 )]
	[DataRow( 32, 16, 8 )]
	[DataRow( 12, 0, 8 )]
	[DataRow( 4, 4, 3 )]
	[DataRow( 1, 1, 1 )]
	public void RecordThreadsLeaveCoresWithSmt( int logical, int physical, int expected )
	{
		Assert.AreEqual( expected, FrameRecorder.RecordThreads( logical, physical ) );
	}

	[TestMethod]
	public void PhysicalCoresAreCounted()
	{
		if ( !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() ) return;
		Assert.IsTrue( CpuCores.Physical > 0 && CpuCores.Physical <= Environment.ProcessorCount, $"{CpuCores.Physical} cores of {Environment.ProcessorCount} processors" );
	}

	[TestMethod]
	public void LinuxCpuListsAreRead()
	{
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 8, 10, 11 }, CpuCores.CpuList( "0-3,8,10-11\n" ) );
		CollectionAssert.AreEqual( new[] { 5 }, CpuCores.CpuList( "5" ) );
	}

	/// <summary>
	/// On Linux (the Steam Deck), cores are the distinct sets of SMT siblings among the CPUs the process may run on: four cores
	/// with two threads each count four whether siblings are numbered next to each other or a core count apart, and only the
	/// cores of the allowed CPUs count.
	/// </summary>
	[TestMethod]
	[DataRow( "adjacent", 8, 4 )]
	[DataRow( "apart", 8, 4 )]
	[DataRow( "adjacent", 4, 2 )]
	[DataRow( "apart", 4, 4 )]
	[DataRow( "none", 4, 4 )]
	public void LinuxCoresAreTheSetsOfSiblings( string numbering, int allowed, int expected )
	{
		var root = Path.Combine( Path.GetTempPath(), $"borealis-cpu-{Guid.NewGuid():N}" );
		try
		{
			for ( int cpu = 0; cpu < 8; cpu++ )
			{
				var topology = Path.Combine( root, $"cpu{cpu}", "topology" );
				Directory.CreateDirectory( topology );
				var siblings = numbering switch
				{
					"adjacent" => $"{cpu & ~1}-{cpu | 1}",
					"apart" => $"{cpu % 4},{cpu % 4 + 4}",
					_ => $"{cpu}",
				};
				File.WriteAllText( Path.Combine( topology, cpu % 2 == 0 ? "core_cpus_list" : "thread_siblings_list" ), siblings + "\n" );
			}

			Assert.AreEqual( expected, CpuCores.CountLinux( root, Enumerable.Range( 0, allowed ) ) );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}

	[TestMethod]
	public void LinuxCoresAreUnknownWithoutTheTopology()
	{
		Assert.AreEqual( 0, CpuCores.CountLinux( Path.Combine( Path.GetTempPath(), $"borealis-no-cpu-{Guid.NewGuid():N}" ), [0, 1] ) );
	}
}
