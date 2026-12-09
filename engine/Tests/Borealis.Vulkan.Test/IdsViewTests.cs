using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Sandbox;
using System.IO;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// The visibility ids views (<see cref="IdsViewLayer"/>; docs/reference/borealis.md, "Visibility ids views"): each pixel's
/// id as a colour by its triangle, instance or draw, over the unlit frame, and what's said where a view has none.
/// </summary>
[TestClass]
[DoNotParallelize]
public class IdsViewTests : RenderGpuTest
{
	const int Width = 320, Height = 200;

	/// <summary>
	/// The ids views map to their modes, draw shaders unlit underneath and take no tools pass.
	/// </summary>
	[TestMethod]
	public void ModesMapToIdsViews()
	{
		var view = new RenderView();
		foreach ( var (mode, ids) in ((int, IdsView)[])[(ToolsViews.VisibilityTriangles, IdsView.Triangles), (ToolsViews.VisibilityInstances, IdsView.Instances), (ToolsViews.VisibilityDraws, IdsView.Draws)] )
		{
			view.ToolsVisMode = mode;
			Assert.AreEqual( ids, ToolsViews.IdsViewOf( view ) );
			Assert.AreEqual( ToolsViews.FullBright, ToolsViews.ShaderMode( view ), "unlit underneath" );
			Assert.AreEqual( ToolsPass.None, ToolsViews.PassOf( view ) );
		}

		view.ToolsVisMode = ToolsViews.ShaderIds;
		Assert.AreEqual( IdsView.None, ToolsViews.IdsViewOf( view ) );
	}

	/// <summary>
	/// The five boxes of one aggregate, and a box drawn by another call, draw their ids: the pixels on them are opaque, in
	/// more colours than one per box (a colour per triangle's first corner), and pixels on no box are left for the frame to
	/// show through. The triangles view shows every call's ids from the first frame it's asked for on a warmed view, in one
	/// word; the instances and draws views make them two (with <c>-ids-normals</c> they're two already), so the instances
	/// view has a colour per box and the draws view draws too. Once no view shows them, the ids go back to one word after
	/// the hold.
	/// </summary>
	[TestMethod]
	[DataRow( 1, false )]
	[DataRow( 4, false )]
	[DataRow( 4, true )]
	public void IdsDrawAsColours( int samples, bool twoWords )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, IdsNormals = twoWords };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.IdsViewShader is null ) Assert.Inconclusive( "borealis_ids_view_cs isn't built, or pass modules are off" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Ids view test" );
			var (world, view, placed, box) = IdsNormalsTests.BoxScene( backend );
			// A box of its own, which the view's call draws after the aggregate's resident one
			var model = backend.LoadModel( "models/dev/box.vmdl" );
			var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Ids view own box", new Color( 0.6f, 0.6f, 0.6f ) ) };
			world.Add( new MeshObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), placed[2].WithPosition( placed[2].Position + new Vector3( 0, 0, 110 ) ) ) );

			IdsViewLayer layer = null;
			byte[] Frame( IdsView mode )
			{
				view.ToolsVisMode = mode switch { IdsView.None => 0, IdsView.Triangles => ToolsViews.VisibilityTriangles, IdsView.Instances => ToolsViews.VisibilityInstances, _ => ToolsViews.VisibilityDraws };
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				layer ??= system.Layers.OfType<IdsViewLayer>().First();
				if ( mode == IdsView.None || layer.LastDrawn is null ) return null;
				var (texture, layout) = BackendDevice.Unwrap( layer.LastDrawn );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( layer.LastDrawn, ImageLayout.CopySource );
				return pixels;
			}

			(int Opaque, int Clear, int Colours) Count( byte[] pixels )
			{
				var (opaque, clear) = (0, 0);
				var colours = new HashSet<int>();
				for ( int i = 0; i < Width * Height; i++ )
				{
					if ( pixels[i * 4 + 3] == 255 )
					{
						opaque++;
						colours.Add( pixels[i * 4] | pixels[i * 4 + 1] << 8 | pixels[i * 4 + 2] << 16 );
					}
					else clear++;
				}

				return (opaque, clear, colours.Count);
			}

			// A warmed view, lit, then the triangles view: its first frame shows every call's ids, as the frames after do
			for ( int i = 0; i < 6; i++ ) Frame( IdsView.None );
			var first = Frame( IdsView.Triangles );
			Assert.AreEqual( IdsViewResult.Drawn, IdsViewLayer.LastResult, "drawn on the first frame" );
			Assert.IsNotNull( first, "the layer drew the ids" );
			byte[] triangles = null;
			for ( int i = 0; i < 3; i++ ) triangles = Frame( IdsView.Triangles );
			Assert.AreEqual( IdsViewResult.Drawn, IdsViewLayer.LastResult );
			var (opaque, clear, colours) = Count( triangles );
			var firstOpaque = Count( first ).Opaque;
			Assert.IsTrue( firstOpaque >= opaque * 98 / 100, $"the first frame has both calls' ids ({firstOpaque} pixels against {opaque})" );
			Assert.IsTrue( opaque > 2000, $"the boxes cover the frame ({opaque} pixels with ids)" );
			Assert.IsTrue( clear > 2000, $"pixels on no box show the frame through ({clear})" );
			Assert.IsTrue( colours >= 3, $"a colour per triangle's first corner, which the boxes' visible faces share ({colours} colours)" );

			Assert.AreEqual( twoWords ? Format.RG32Uint : Format.R32Uint, backend.IdsFormatOf( system.MainPass ), "the triangles view needs one word" );
			// The instances view needs the second word: its ids target is made again for it, on a worker while loading
			byte[] instances = null;
			for ( int i = 0; i < 6 && IdsViewLayer.LastResult != IdsViewResult.Drawn || i == 0; i++ ) instances = Frame( IdsView.Instances );
			Assert.AreEqual( IdsViewResult.Drawn, IdsViewLayer.LastResult );
			Assert.AreEqual( Format.RG32Uint, backend.IdsFormatOf( system.MainPass ), "two words for the instances view" );
			var (boxes, _, boxColours) = Count( instances );
			Assert.IsTrue( boxes > 2000 );
			Assert.IsTrue( boxColours is >= 5 and <= 7, $"a colour per box ({boxColours} colours)" );

			var draws = Frame( IdsView.Draws );
			Assert.AreEqual( IdsViewResult.Drawn, IdsViewLayer.LastResult );
			var (drawn, _, drawColours) = Count( draws );
			Assert.IsTrue( drawn > 2000 && drawColours is >= 1 and <= 5, $"a colour per draw record ({drawColours} colours over {drawn} pixels)" );

			// Lit again: once the hold is past, the ids are one word again unless -ids-normals keeps them two
			view.ToolsVisMode = 0;
			for ( int i = 0; i < BackendDevice.IdsHoldFrames + 4; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
			}

			Assert.AreEqual( twoWords ? Format.RG32Uint : Format.R32Uint, backend.IdsFormatOf( system.MainPass ) );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			// Each ids format's pipelines are made on workers: done before the backend's shaders go
			Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 30 ) );
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
