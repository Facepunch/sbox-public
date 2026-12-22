using Borealis.Backend;
using Borealis.Gpu;

namespace BorealisVulkanTests;

[TestClass]
public class ResidentLodBudgetTests
{
	static bool Rejected( BackendContext.ResidentGroup group, float width = 1000, float tangent = 1, bool texels = false, object fadeView = null )
	{
		var view = new GpuContext.GpuDrivenCull { LodWidth = width, LodCamera = new Vector4( 0, 0, 0, tangent ), LodTexels = texels, FadeView = fadeView };
		return group.Outside( view, new BackendContext.GroupPlanes( view ) );
	}

	[TestMethod]
	public void NearestPointMustPassEveryOwnersScaledSwitch()
	{
		var group = new BackendContext.ResidentGroup { Low = new Vector3( 101, 0, 0 ), High = new Vector3( 120, 1, 1 ) };
		group.IncludeLod( 0, 2, [0, 5], [1, 2], false );
		Assert.IsTrue( Rejected( group ) );
		Assert.IsFalse( Rejected( group, tangent: 0.5f ) );
		Assert.IsFalse( Rejected( group, width: 0 ) );
		Assert.IsFalse( Rejected( group, tangent: 0 ) );
		Assert.IsFalse( Rejected( group, width: 5, texels: true ) );
		Assert.IsTrue( Rejected( group, width: 4, texels: true ) );
		group.Low = new Vector3( 100.001f, 0, 0 );
		Assert.IsFalse( Rejected( group ), "within the rounding margin" );
		group.Low = new Vector3( 101, 0, 0 );
		group.IncludeLod( 1, 3, [0, 9, 11], [1], false );
		Assert.IsFalse( Rejected( group ), "the coarser batch still draws" );
	}

	[TestMethod]
	public void FixedLevelsHistoryAndMissingSwitchesKeepTheGroup()
	{
		var group = new BackendContext.ResidentGroup { Low = new Vector3( 200, 0, 0 ), High = new Vector3( 250, 1, 1 ) };
		group.IncludeLod( 0, 2, [0, 1], [1], false );
		Assert.IsTrue( Rejected( group ) );
		var fixedLod = group;
		fixedLod.IncludeLod( 0, 2, [0, 1], [1, -1], false );
		Assert.IsFalse( Rejected( fixedLod ) );
		var fading = group;
		fading.IncludeLod( 0, 2, [0, 1], [1], true );
		Assert.IsFalse( Rejected( fading, fadeView: new object() ) );
		Assert.IsTrue( Rejected( fading ), "secondary views switch levels without fade history" );
		var zero = group;
		zero.IncludeLod( 0, 2, [0, 0], [1], false );
		Assert.IsFalse( Rejected( zero ) );
		var last = group;
		last.IncludeLod( 1, 2, [0, 1, 2], [1], false );
		Assert.IsFalse( Rejected( last ) );
		group.Low = new Vector3( 0.25f, 0, 0 );
		Assert.IsFalse( Rejected( group, tangent: 100 ) );
	}
}
