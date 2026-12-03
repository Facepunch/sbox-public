using System;

namespace EngineTests;

/// <summary>
/// The obsolete <see cref="Graphics.RenderToTexture(SceneCamera, Texture)"/> games still call for minimaps, security cameras
/// and thumbnails renders as <c>CameraComponent.RenderToTexture</c> does; it returned false
/// and drew nothing.
/// </summary>
[TestClass]
public class LegacyRenderToTextureTest
{
#pragma warning disable CS0618 // The obsolete entry point is what's tested

	[TestMethod]
	public void NothingToRenderOrNothingToRenderIntoIsFalse()
	{
		var world = new SceneWorld();
		try
		{
			using var camera = new SceneCamera( "legacy" ) { World = world };
			Assert.IsFalse( Graphics.RenderToTexture( null, null ) );
			Assert.IsFalse( Graphics.RenderToTexture( camera, null ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void ComponentsCameraRendersThroughItsComponent()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();
		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.ClearFlags = ClearFlags.All;
		camera.BackgroundColor = Color.Green;

		try
		{
			Assert.IsTrue( Graphics.RenderToTexture( camera.SceneCamera, color ) );
			AssertMostly( color, new Color32( 0, 255, 0, 255 ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void SceneCameraOfItsOwnRendersItsWorld()
	{
		TestGraphics.Require();
		var world = new SceneWorld();
		try
		{
			using var camera = new SceneCamera( "legacy" ) { World = world, BackgroundColor = Color.Red, ClearFlags = ClearFlags.All };
			using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();

			Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
			AssertMostly( color, new Color32( 255, 0, 0, 255 ) );
		}
		finally
		{
			world.Delete();
		}
	}

#pragma warning restore CS0618

	/// <summary>Most of the target is the camera's background: an empty world drew into it.</summary>
	static void AssertMostly( Texture target, Color32 expected )
	{
		var pixels = target.GetPixels( 0 );
		var matching = pixels.Count( p => Math.Abs( p.r - expected.r ) < 8 && Math.Abs( p.g - expected.g ) < 8 && Math.Abs( p.b - expected.b ) < 8 );
		Assert.IsTrue( matching > pixels.Length / 2, $"{matching} of {pixels.Length} pixels are the background; the first is {pixels[0].r},{pixels[0].g},{pixels[0].b}" );
	}
}
