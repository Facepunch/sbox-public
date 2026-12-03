namespace SceneTests;

/// <summary>
/// A scene object lit from a bake (<c>SceneObject.SetLightmap</c>), which has no native object: every draw reads its
/// lightmaps and it isn't lit from probe volumes, through material changes too, until it's lit normally again.
/// </summary>
[TestClass]
public class SceneObjectLightmapTests
{
	static System.Collections.Generic.List<SceneObjectDraw> Draws( SceneObject so )
	{
		var draws = new System.Collections.Generic.List<SceneObjectDraw>();
		so.GetDraws( draws );
		return draws;
	}

	[TestMethod]
	public void LightmappedObjectsReadTheirLightmapsAndNoProbes()
	{
		var world = new SceneWorld();
		try
		{
			var so = new SceneObject( world, Model.Load( "models/dev/box.vmdl" ) );
			Assert.IsTrue( so.ResolvesDraws, "made by managed code" );
			Assert.IsTrue( so.Flags.NeedsLightProbe, "its material asks for a probe volume" );
			Assert.IsTrue( Draws( so ).Count > 0 && Draws( so ).All( x => !x.Lightmapped ), "a model's draws aren't lightmapped" );

			var bake = new LightmapTextures( Texture.White, Texture.White, Texture.Black, Texture.White );
			so.SetLightmap( bake );
			Assert.AreSame( bake, so.Lightmap );
			Assert.IsFalse( so.Flags.NeedsLightProbe, "lit from the bake, not a probe volume" );
			Assert.IsTrue( Draws( so ).All( x => x.Lightmapped ), "every draw reads the lightmaps" );

			so.UpdateFlagsBasedOnMaterial();
			Assert.IsFalse( so.Flags.NeedsLightProbe, "its materials don't ask for a probe again while it's lightmapped" );

			so.SetLightmap();
			Assert.IsNull( so.Lightmap );
			Assert.IsTrue( so.Flags.NeedsLightProbe, "lit normally again, its materials decide" );
			Assert.IsTrue( Draws( so ).All( x => !x.Lightmapped ) );

			so.SetLightmap( new LightmapTextures( Texture.White, null, Texture.Black, Texture.White ) );
			Assert.IsNull( so.Lightmap, "a bake missing a texture lights nothing" );
			Assert.IsTrue( so.Flags.NeedsLightProbe );
		}
		finally
		{
			world.Delete();
		}
	}
}
