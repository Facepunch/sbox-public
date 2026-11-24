using Sandbox.SceneRenderer.Gpu;

namespace SceneTests.Components;

[TestClass]
public class MapLightBakeIndexTests
{
	static int AppliedBakeIndex( int index )
	{
		var world = new SceneWorld();
		try
		{
			var light = new ScenePointLight( world, Vector3.Zero, 100, Color.White );
			new Light.LegacyLightData { BakeLightIndex = index, BakeLightIndexScale = 1 }.ApplyTo( light.lightNative );

			Assert.IsTrue( RenderContext.PackSceneLight( light, out _, out _, out var applied ) );
			return applied;
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( -1 )]
	[DataRow( 0 )]
	[DataRow( 254 )]
	public void IndexInsideTheLightMappingIsKept( int index )
	{
		Assert.AreEqual( index, AppliedBakeIndex( index ) );
	}

	[TestMethod]
	[DataRow( 255 )]
	[DataRow( 256 )]
	[DataRow( 0x10000000 )]
	[DataRow( int.MaxValue )]
	[DataRow( -2 )]
	[DataRow( int.MinValue )]
	public void IndexOutsideTheLightMappingBecomesDynamic( int index )
	{
		Assert.AreEqual( -1, AppliedBakeIndex( index ) );
	}
}
