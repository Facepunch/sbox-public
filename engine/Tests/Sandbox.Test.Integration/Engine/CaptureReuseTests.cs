using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;

namespace EngineTests;

/// <summary>
/// Copied images can outlive their views. Recurring destinations keep their history, and a reused view
/// starts over for a different subject.
/// </summary>
[TestClass]
public class CaptureReuseTests
{
	const int Size = 64;

	/// <summary>Each thumbnail keeps its pixels, but only recent captures keep a renderer.</summary>
	[TestMethod]
	public void RetainedThumbnailsReleaseTheirViews()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.ClearFlags = ClearFlags.All;
		camera.EnablePostProcessing = false;
		var images = new Texture[100];
		var bridge = (SceneBridge)SceneRenderer.Borealis;
		try
		{
			for ( int i = 0; i < images.Length; i++ )
			{
				Application.FrameCount++;
				images[i] = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create();
				camera.BackgroundColor = i % 2 == 0 ? Color.Red : Color.Blue;
				Assert.IsTrue( camera.RenderToTexture( images[i] ) );
			}

			Assert.IsTrue( bridge.HoldsViewsOf( camera.SceneCamera ) );
			Application.FrameCount += 61;
			SceneRenderer.BeginFrame();
			Assert.IsFalse( bridge.HoldsViewsOf( camera.SceneCamera ), "retaining the images kept their camera views" );
			for ( int i = 0; i < images.Length; i++ )
			{
				var pixel = images[i].GetPixel( Size / 2, Size / 2 );
				Assert.AreEqual( i % 2 == 0 ? 255 : 0, pixel.r, 2, $"image {i} red" );
				Assert.AreEqual( i % 2 == 0 ? 0 : 255, pixel.b, 2, $"image {i} blue" );
			}
		}
		finally
		{
			foreach ( var image in images ) image?.Dispose();
			scene.Destroy();
		}
	}

	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 10 )]
	public void ARepeatedTextureRenderKeepsItsView( int interval )
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		var other = scene.CreateObject().Components.Create<CameraComponent>();
		var bridge = (SceneBridge)SceneRenderer.Borealis;
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create();
		using var otherTarget = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create();
		try
		{
			Application.FrameCount++;
			Assert.IsTrue( camera.RenderToTexture( target ) );
			// A window camera sweeps idle views even on frames the feed skips.
			Application.FrameCount += (ulong)interval;
			Assert.IsTrue( other.RenderToTexture( otherTarget ) );
			Assert.AreEqual( interval == 2, bridge.HoldsViewsOf( camera.SceneCamera ), "first capture" );
			Assert.IsTrue( camera.RenderToTexture( target ) );
			Application.FrameCount += 10;
			Assert.IsTrue( other.RenderToTexture( otherTarget ) );
			Assert.IsTrue( bridge.HoldsViewsOf( camera.SceneCamera ), "a repeated capture keeps its history" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void AReusedBitmapViewDrawsAsAFreshOne()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		var world = new SceneWorld();
		try
		{
			_ = new SceneDirectionalLight( world, Rotation.From( 45, 30, 0 ), Color.White );
			var floor = new SceneModel( world, Model.Load( "models/dev/plane.vmdl" ), new Transform( new Vector3( 0, 0, -40 ) ) );
			var box = new SceneModel( world, Model.Load( "models/dev/box.vmdl" ), Transform.Zero ) { ColorTint = Color.White };

			SceneCamera Camera()
			{
				var camera = new SceneCamera( "capture reuse" ) { World = world, Position = new Vector3( -200, 0, 40 ), Rotation = Rotation.From( 10, 0, 0 ), FieldOfView = 60, BackgroundColor = Color.Black };
				camera.Tonemap.Enabled = true;
				camera.EnableScreenSpaceReflections = true;
				return camera;
			}

			Color32[] Render( SceneCamera camera )
			{
				Application.FrameCount++;
				using var bitmap = new Bitmap( Size, Size );
				camera.RenderToBitmap( bitmap );
				return bitmap.GetPixels32();
			}

			using var reused = Camera();

			// The first subject, bright, for long enough that the exposure and the reflections settle on it
			for ( int i = 0; i < 120; i++ ) Render( reused );

			// The second, dark: drawn into a new bitmap by the reused view, and by a fresh camera's first
			box.ColorTint = new Color( 0.05f, 0.05f, 0.05f );
			floor.ColorTint = new Color( 0.05f, 0.05f, 0.05f );
			var afterReuse = Render( reused );
			using var fresh = Camera();
			var first = Render( fresh );

			var differing = 0;
			for ( int i = 0; i < first.Length; i++ )
			{
				var (a, b) = (afterReuse[i], first[i]);
				if ( System.Math.Abs( a.r - b.r ) > 2 || System.Math.Abs( a.g - b.g ) > 2 || System.Math.Abs( a.b - b.b ) > 2 ) differing++;
			}

			Assert.AreEqual( 0, differing, "the reused view draws the new subject as a fresh view's first frame does" );
		}
		finally
		{
			world.Delete();
		}
	}
}
