using Sandbox.Engine;

namespace AudioTests;

[TestClass]
public class CollisionSoundTest
{
	[TestMethod]
	public void ReplicatedImpactResolvesSurfaceAcrossDifferentLoadOrders()
	{
		using var scope = new GlobalContext.GlobalContextScope( new GlobalContext() );

		var serverMetal = new Surface { Index = 1, NameHash = 0x12340001 };
		var clientMetal = new Surface();
		var clientRubber = new Surface();
		clientRubber.RegisterSurface( 1, 0x56780001 );
		clientMetal.RegisterSurface( 2, serverMetal.NameHash );

		Assert.AreSame( clientRubber, Surface.FindByIndex( serverMetal.Index ) );
		Assert.AreSame( clientMetal, Surface.FindByNameHash( serverMetal.NameHash ) );

		clientMetal.UnregisterSurface();
		Assert.IsNull( Surface.FindByNameHash( serverMetal.NameHash ) );
	}

	[TestMethod]
	public void SurfaceLookupTracksReloadAndReplacement()
	{
		using var scope = new GlobalContext.GlobalContextScope( new GlobalContext() );
		var original = new Surface();
		original.RegisterSurface( 1, 100 );
		original.RegisterSurface( 2, 200 );
		Assert.IsNull( Surface.FindByNameHash( 100 ) );
		Assert.IsFalse( Surface.All.ContainsKey( 1 ) );

		var replacement = new Surface();
		replacement.RegisterSurface( 2, 200 );
		original.UnregisterSurface();
		Assert.AreSame( replacement, Surface.FindByNameHash( 200 ) );

		using ( new GlobalContext.GlobalContextScope( new GlobalContext() ) )
		{
			Assert.IsNull( Surface.FindByNameHash( 200 ) );
		}

		Assert.AreSame( replacement, Surface.FindByNameHash( 200 ) );
		GlobalContext.Current.ClearSurfaces();
		Assert.AreEqual( 0, Surface.All.Count );
		Assert.IsNull( Surface.FindByNameHash( 200 ) );
	}
}
