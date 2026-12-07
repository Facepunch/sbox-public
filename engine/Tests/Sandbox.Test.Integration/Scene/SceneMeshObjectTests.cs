using System;

namespace SceneTests;

/// <summary>
/// A mesh object (the editor's tool render context) keeps its vertex buffer in managed code with no native object,
/// draws as a custom object, and takes new data, vertex ranges and bounds.
/// </summary>
[TestClass]
public class SceneMeshObjectTests
{
	static readonly Vector3[] Line = [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 )];

	[TestMethod]
	public void MeshToolOverlaysDrawInTheirLayers()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var faceMaterial = Material.Load( "materials/tools/selection_overlay.vmat" );
			using var overlay = new ToolRenderable( context =>
			{
				context.IgnoreDepth = false;
				context.Color = Color.Yellow;
				context.LineThickness = 3;
				Vector3[] positions = [new( 0, -30, -15 ), new( 0, 0, 15 ), new( 0, 30, -15 ), new( 0, -30, 15 ), new( 0, 30, 15 )];
				context.DrawIndexedLines( positions, [2, 0, 3, 4] );
				context.IgnoreDepth = true;
				context.Color = Color.Yellow.WithAlpha( 0.1f );
				context.DrawIndexedLines( positions, [2, 0, 3, 4] );
				context.IgnoreDepth = false;
				context.Color = Color.Green;
				context.DrawPoints( positions.AsSpan( 1, 1 ), 8 );
				context.IgnoreDepth = true;
				context.Color = Color.Green.WithAlpha( 0.2f );
				context.DrawPoints( positions.AsSpan( 1, 1 ), 8 );
				context.Color = Color.Red.WithAlpha( 0.3f );
				context.DrawTriangles( [new( 0, -12, -5 ), new( 0, 0, 6 ), new( 0, 12, -5 )], faceMaterial );
			} );
			overlay.Update( world );

			using var camera = new SceneCamera( "mesh tools" ) { World = world, Position = new Vector3( -100, 0, 0 ), BackgroundColor = Color.Black };
			using var target = Texture.CreateRenderTarget().WithSize( 128, 128 ).WithFormat( ImageFormat.RGBA8888 ).Create( "mesh tools" );
			Assert.IsTrue( camera.RenderToTexture( target, null, default, out _ ) );
			Graphics.FlushGPU();
			var pixels = target.GetPixels();
			Assert.IsTrue( pixels.Count( p => p.r > 240 && p.g > 240 && p.b < 50 ) >= 20, "edge endpoints form a visible segment" );
			Assert.IsTrue( pixels.Count( p => p.g > 240 && p.r < 50 ) >= 16, "vertex expands into a visible sprite" );

			camera.OnRenderStageHook = ( stage, _ ) =>
			{
				if ( stage == Sandbox.Rendering.Stage.AfterPostProcess )
					Graphics.Clear( Color.Blue, clearDepth: false, clearStencil: false );
			};
			Assert.IsTrue( camera.RenderToTexture( target, null, default, out _ ) );
			Graphics.FlushGPU();
			pixels = target.GetPixels();
			Assert.IsTrue( pixels.Count( p => p.r > 245 && p.g > 245 && p.b < 15 ) >= 20, "selected edges retain bright yellow after post-processing" );
			var marker = camera.ToScreenNormal( new Vector3( 0, 0, 15 ) ) * 128;
			var middle = pixels[(int)marker.y * 128 + (int)marker.x];
			Assert.IsTrue( middle.r < 8 && middle.g > 245 && middle.b < 8, $"the marker covers the crossing edge ({middle})" );
			Assert.IsTrue( pixels[0].b > 240, "the post-process stage replaced the scene colour" );
			Assert.IsTrue( pixels.Count( p => p.g > 240 && p.r < 50 && p.b < 50 ) >= 16, "vertex markers retain their colour over the processed scene" );
			Assert.IsTrue( pixels.Count( p => p.r > 70 && p.g < 5 && p.b > 100 ) >= 16, "the selected face blends over the processed scene" );

			camera.Position = new Vector3( 100, 0, 0 );
			camera.Rotation = Rotation.FromYaw( 180 );
			int RenderFacePixels()
			{
				Assert.IsTrue( camera.RenderToTexture( target, null, default, out _ ) );
				Graphics.FlushGPU();
				return target.GetPixels().Count( p => p.r > 70 && p.g < 5 && p.b > 100 );
			}
			Assert.AreEqual( 0, RenderFacePixels(), "backfacing selection is culled" );
			faceMaterial = Material.Load( "materials/tools/selection_overlay_nocull.vmat" );
			overlay.MarkDirty();
			overlay.Update( world );
			Assert.IsTrue( RenderFacePixels() >= 16, "backface selection shows the reverse side" );

			var cube = Model.Cube;
			float scale = 32 / cube.Bounds.Size.x;
			var center = new Vector3( 50, 0, 0 );
			_ = new SceneObject( world, cube, new Transform( center - cube.Bounds.Center * scale, Rotation.Identity, scale ) );
			Assert.AreEqual( 0, RenderFacePixels(), "enabling backface selection still respects opaque scene depth" );
			var occluded = target.GetPixels();
			Assert.IsFalse( occluded.Any( p => p.r > 180 && p.g > 180 && p.b < 80 ), "the bright edge is hidden by the cube" );
			Assert.IsTrue( occluded.Count( p => p.r > 8 && p.r < 110 && p.g == p.r && p.b > 180 ) >= 12, "the faint through-wall edge remains" );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void MeshObjectsAreManaged()
	{
		var world = new SceneWorld();
		try
		{
			var material = Material.Load( "materials/default/white.vmat" );
			var bounds = new BBox( Vector3.Zero, new Vector3( 10, 10, 0 ) );
			var so = SceneMeshObject.Create( world, material, Graphics.PrimitiveType.Lines, Line.AsSpan(), bounds );
			Assert.IsTrue( so.IsValid() );
			Assert.IsTrue( so.OwnsRenderObject, "drawn as a custom object" );
			Assert.AreEqual( 4, so.VertexCount );
			Assert.AreEqual( bounds, so.WorldBounds );

			so.Transform = new Transform( new Vector3( 100, 0, 0 ) );
			Assert.AreEqual( bounds.Translate( new Vector3( 100, 0, 0 ) ), so.WorldBounds, "bounds follow the transform" );

			so.SetVertexBufferData( new Vector3[] { new( 1, 1, 1 ), new( 2, 2, 2 ), new( 2, 2, 2 ), new( 3, 3, 3 ) }.AsSpan() );
			so.SetVertexRange( 2, 2 );
			Assert.ThrowsException<System.ArgumentOutOfRangeException>( () => so.SetVertexRange( 3, 2 ) );
			Assert.ThrowsException<System.ArgumentException>( () => so.SetVertexBufferData( new Vector3[2].AsSpan() ) );

			lock ( world.InternalSceneObjects ) Assert.IsTrue( world.InternalSceneObjects.Contains( so ) );
			so.Delete();
			Assert.IsFalse( so.IsValid() );
			Assert.ThrowsException<System.InvalidOperationException>( () => so.SetVertexRange( 0, 2 ) );
			world.DeletePendingObjects();
			lock ( world.InternalSceneObjects ) Assert.IsFalse( world.InternalSceneObjects.Contains( so ) );
			Assert.AreEqual( 0, so.VertexCount, "its buffers go with it" );
		}
		finally
		{
			world.Delete();
		}
	}
}
