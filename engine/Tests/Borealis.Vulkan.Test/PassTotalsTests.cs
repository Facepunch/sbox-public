using Borealis.Backend;
using Sandbox.BorealisLab.Maps;

namespace BorealisVulkanTests;

/// <summary>
/// borealislab -passes' totals (<see cref="PassTotals"/>): a pass timed inside another of its list's (light binning inside its
/// view's setup, <see cref="PassTimer.Timing.Nested"/>) has its own row, and the time in timed passes counts the outer one
/// only; another list's pass running meanwhile (async compute) counts in full, whatever its timestamps.
/// </summary>
[TestClass]
public class PassTotalsTests
{
	static PassTimer.Timing Pass( string name, double start, double end, bool nested = false ) => new( name, PassTimer.ScopeKind.Pass, start, end, default, default ) { Nested = nested };

	[TestMethod]
	public void NestedPassesCountOnceInTheTotal()
	{
		var totals = new PassTotals();
		totals.Add( [Pass( "Setup", 0.0, 1.0 ), Pass( "Light binning", 0.5, 0.7, nested: true ), Pass( "Opaque", 1.0, 3.0 )] );

		Assert.AreEqual( 3.0, totals.MsInPasses, 1e-9, "setup's 1.0 ms with binning's 0.2 inside it, and opaque's 2.0" );
		var ms = totals.MsPerName();
		Assert.AreEqual( 0.2, ms["Light binning"], 1e-9, "binning keeps its own row" );
		Assert.AreEqual( 1.0, ms["Setup"], 1e-9 );
	}

	[TestMethod]
	public void ConcurrentPassesCountInFull()
	{
		var totals = new PassTotals();
		totals.Add( [Pass( "Setup", 0.0, 1.0 ), Pass( "Async compute", 0.5, 0.7 ), Pass( "Opaque", 1.0, 3.0 )] );
		Assert.AreEqual( 3.2, totals.MsInPasses, 1e-9, "another list's pass inside setup's time counts" );
	}
}
