using Borealis.Backend;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

[TestClass]
public class ResidentHiZBudgetTests
{
	// A mixed group of 40 moving and 24 static entries, then 64 static entries in the same run.
	// An unstamped run and a partial static run follow.
	static BackendContext.ResidentAssignment Assignment()
	{
		const uint ids = 8 | 1;
		BatchRecord[] batches =
		[
			new() { Run = 0, Count = 40, Flags = ids | BackendContext.BatchNoHiZ },
			new() { Run = 0, Count = 88, Flags = ids },
			new() { Run = 1, Count = 32, Flags = ids, FirstVisibility = GpuDrivenTables.NoVisibility },
			new() { Run = 1, Count = 32, Flags = ids, FirstVertexBit = GpuDrivenTables.NoVisibility },
			new() { Run = 2, Count = 3, Flags = ids },
		];
		var plan = new GpuDrivenPlan
		{
			Key = new GpuDrivenPlan.CallKey( 1, default, default, 1, true, true, false, true, false, default ),
			Fragments = 195,
			Written = 195,
			BatchRecords = MemoryMarshal.Cast<BatchRecord, uint>( batches.AsSpan() ).ToArray(),
			Runs = [(0, default, default, 0, 128), (1, default, default, 128, 64), (2, default, default, 192, 3)],
		};
		return new BackendContext.ResidentAssignment { Plan = plan, HiZ = true };
	}

	[TestMethod]
	public void CompactSecondPhaseMatchesIndirectRunsAndCandidateTail()
	{
		var work = Assignment();
		work.BeginBudget();
		work.Reject( new() { Run = 0, CompactRun = -1, HiZCount = 24 }, 64 );
		work.FinishBudget();
		Assert.AreEqual( 131, work.Slots );
		Assert.AreEqual( 67, work.HiZSlots );
		Assert.AreEqual( (0, 64), work.SecondPhase[0] );
		Assert.AreEqual( (64, 0), work.SecondPhase[1] );
		Assert.AreEqual( (64, 3), work.SecondPhase[2] );

		var layout = BackendContext.ResidentRegion( work );
		Assert.AreEqual( work.Slots, layout.HiZFirstSlot );
		Assert.AreEqual( (work.Slots + work.HiZSlots) * GpuDrivenTables.InstanceStride, layout.FragmentWords - layout.Instances );
		var bytes = new byte[layout.Bytes];
		var first = MemoryMarshal.Cast<uint, MultiDraw>( work.Words.AsSpan() );
		var tail = BackendContext.WriteHiZTail( bytes, layout.HiZ, first, layout.HiZFirstSlot, secondPhase: work.SecondPhase );
		var second = MemoryMarshal.Cast<byte, MultiDraw>( bytes.AsSpan( tail.Runs2, 3 * MultiDraw.Size ) );
		Assert.AreEqual( 131u, second[0].FirstSlot );
		Assert.AreEqual( 195u, second[2].FirstSlot );
		Assert.AreEqual( layout.Bytes, tail.Candidates + HiZCandidates.Size + work.HiZSlots * HiZCandidate.Size );
	}

	[TestMethod]
	public void EmptyRunKeepsAValidOffsetWithoutIssuingADraw()
	{
		var work = Assignment();
		work.BeginBudget();
		work.Reject( new() { Run = 1, CompactRun = -1 }, 64 );
		work.FinishBudget();
		Assert.AreEqual( 0, work.Counts[1] );
		Assert.AreEqual( 128u, work.Words[2] );
		Assert.AreEqual( 129u, work.Words[4] );
		Assert.AreEqual( 132, work.Slots );
		Assert.AreEqual( 91, work.HiZSlots );
	}

	[TestMethod]
	public void ViewWithOnlyFirstPhaseDrawsSkipsTailAndReusesBudgetOnTurn()
	{
		var work = Assignment();
		work.BeginBudget();
		work.Reject( new() { Run = 0, CompactRun = -1, HiZCount = 24 }, 64 );
		work.Reject( new() { Run = 0, CompactRun = -1, HiZCount = 64 }, 64 );
		work.Reject( new() { Run = 2, CompactRun = -1, HiZCount = 3 }, 3 );
		work.FinishBudget();
		Assert.AreEqual( 64, work.Candidates );
		Assert.IsFalse( work.HiZ );
		Assert.AreEqual( 0, BackendContext.ResidentRegion( work ).HiZ );

		work.HiZ = true;
		work.BeginBudget();
		work.FinishBudget();
		Assert.AreEqual( 91, work.HiZSlots );
		Assert.AreEqual( (88, 3), work.SecondPhase[2] );

		// An unsupported dispatch must still reserve two full sets even on a pooled assignment.
		work.Budgeted = false;
		Assert.IsTrue( work.SecondPhase.IsEmpty );
		var full = BackendContext.ResidentRegion( work );
		Assert.AreEqual( 2 * work.Plan.Written * GpuDrivenTables.InstanceStride, full.FragmentWords - full.Instances );
	}
}
