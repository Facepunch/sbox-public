namespace EngineTests;

/// <summary>
/// Overlays drawn over a camera's finished output on Borealis.Vulkan read the scene's depth (<c>Depth::Get</c>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisVulkanOverlayDepthTest
{
	const int Size = 64;

	/// <summary>
	/// The terrain brush preview projects onto the depth under it. Without the frame's depth chain it drew nothing.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 4 )]
	public void TheTerrainBrushDrawsOnWhatIsUnderIt( int samples )
	{
		TestGraphics.Require();

		var before = BorealisVulkanFrame.TextureRenderSamples;
		var model = Model.Load( "models/dev/box.vmdl" );
		var brush = Material.FromShader( "shaders/tools/terrain_brush.shader" );
		var side = model.Bounds.Size.y;
		var front = model.Bounds.Center.WithX( model.Bounds.Mins.x );
		var world = new SceneWorld();
		try
		{
			BorealisVulkanFrame.TextureRenderSamples = samples;
			_ = new SceneModel( world, model, Transform.Zero );

			// A quad over the whole view in both windings: the shader finds what's under each pixel from the depth
			Vector3 a = new( 0, -side, -side ), b = new( 0, side, -side ), c = new( 0, side, side ), d = new( 0, -side, side );
			Vertex[] quad = [new( a ), new( b ), new( c ), new( a ), new( c ), new( d ), new( c ), new( b ), new( a ), new( d ), new( c ), new( a )];
			_ = new SceneCustomObject( world )
			{
				RenderLayer = SceneRenderLayer.OverlayWithDepth,
				Transform = new Transform( front ),
				Bounds = BBox.FromPositionAndSize( front, side * 4 ),
				RenderOverride = _ =>
				{
					var attributes = new RenderAttributes();
					attributes.Set( "Brush", Texture.White );
					attributes.Set( "Radius", side * 0.25f );
					attributes.Set( "Color", Color.Red );
					Graphics.Draw( quad, quad.Length, brush, attributes );
				},
			};

			using var camera = new SceneCamera( "overlay depth" ) { World = world, Position = front - Vector3.Forward * side * 1.5f, Rotation = Rotation.Identity, FieldOfView = 60, BackgroundColor = Color.Black };
			using var bitmap = new Bitmap( Size, Size );
			for ( int frame = 0; frame < 10; frame++ )
			{
				System.Threading.Thread.Sleep( 20 );
				camera.RenderToBitmap( bitmap );
			}

			// The box covers the middle 37 pixels, the brush the middle half of it
			var pixels = bitmap.GetPixels();
			Assert.IsTrue( Red( 32 ), "the brush on the box" );
			Assert.IsFalse( Red( 17 ), "the box past the brush's radius" );
			Assert.IsFalse( Red( 4 ), "the background" );

			bool Red( int x ) => pixels[Size / 2 * Size + x] is { r: > 0.5f, g: < 0.1f, b: < 0.1f };
		}
		finally
		{
			BorealisVulkanFrame.TextureRenderSamples = before;
			world.Delete();
		}
	}
}
