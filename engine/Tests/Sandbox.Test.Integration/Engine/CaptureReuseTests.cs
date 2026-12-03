namespace EngineTests;

/// <summary>
/// A camera rendering into a new bitmap each time (a camera preview, <c>RenderToPixmap</c>) reuses the view of the last,
/// disposed one; what it kept from the last frames (exposure, screen-space reflections, a temporal upscaler's history) is
/// the last subject's, and starts over: the new subject draws as a fresh view of it does.
/// </summary>
[TestClass]
public class CaptureReuseTests
{
	const int Size = 64;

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
