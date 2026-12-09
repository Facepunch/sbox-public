using Borealis.Backend;

namespace BorealisVulkanTests;

/// <summary>
/// The resident cull's per-frame state lets go of the views it named: kept in its pool, last frame's assignments held a closed
/// game's views, and so their visibility resources (three views' worth, ~430 MiB) at the menu, where nothing culls.
/// </summary>
[TestClass]
public class ResidentCullStateTests
{
	[TestMethod]
	public void LastFramesAssignmentsLetGoOfTheirViews()
	{
		var culls = new ResidentCullState();
		culls.BeginFrame( 1, null );
		var view = new object();
		var assignment = culls.Add( view, null, 1 );
		Assert.IsNotNull( assignment );
		assignment.Visibility = new BackendDevice.VisibilityView();
		Assert.AreSame( view, assignment.View );

		culls.BeginFrame( 2, null );
		Assert.IsNull( assignment.View, "the view is let go of" );
		Assert.IsNull( assignment.Visibility, "and its visibility" );
		Assert.IsNull( culls.Take( view, null, 2 ), "nor is it found in the new frame" );
	}

	/// <summary>
	/// A resident list dropped as the camera moves retires its plans at once, so the next frame frees their buffers: kept until
	/// the list was collected, they took 2+ GB of video memory (Facepunch/sbox-public#12547).
	/// </summary>
	[TestMethod]
	public void ADroppedListsPlansAreRetired()
	{
		var plans = new GpuDrivenPlans();
		var first = new GpuDrivenPlan { Key = new GpuDrivenPlan.CallKey( 1, default, default, 1, false, false, false, false, false, default ) };
		var second = new GpuDrivenPlan { Key = first.Key with { Mode = 2 } };
		plans.Keep( first );
		plans.Keep( second );

		plans.RetireAll();
		Assert.IsTrue( first.Retired && second.Retired );
		Assert.AreEqual( 0, plans.Count );
	}
}

