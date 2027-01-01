using Borealis;
using Sandbox.Rendering;
using System;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace EngineTests;

/// <summary>
/// A terrain's normal bake runs inside its scene object's draw, which the scene redraws every frame, yet the bake itself runs
/// once: on a Borealis.Vulkan device it has to run even when its compute pipeline isn't made yet.
/// </summary>
[TestClass]
public class BorealisVulkanTerrainNormalBakeTest
{
	/// <summary>
	/// Rust Legacy's terrain and grass drew dark: the bake was dispatched from the terrain's draw on the first frame, inside
	/// the custom objects' scope of draws redrawn every frame, so its variant was made on a worker and the dispatch skipped.
	/// The bake had been taken and never ran again, the normal map stayed zero (normals lying flat), and every pixel lit
	/// from it was lit edge-on.
	/// </summary>
	[TestMethod]
	[DataRow( 0, 0 )]
	[DataRow( 5, 3 )] // after an edit, only its region
	public void ABakeQueuedOnAFreshDeviceRunsInTheRedrawnDraw( int regionX, int regionY )
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		var world = new SceneWorld();
		try
		{
			const int size = 16;
			var heights = new ushort[size * size];
			Array.Fill( heights, (ushort)32768 );
			using var heightMap = Texture.Create( size, size, ImageFormat.R16 ).WithUAVBinding()
				.WithData( System.Runtime.InteropServices.MemoryMarshal.AsBytes( heights.AsSpan() ).ToArray() ).Finish();
			using var normalMap = Texture.Create( size, size, ImageFormat.RG1616 ).WithUAVBinding().WithName( "terrain_normalmap" ).Finish();

			// As Terrain records it
			var bake = new CommandList( "TerrainNormalBake" );
			bake.Attributes.Set( "Heightmap", heightMap );
			bake.Attributes.Set( "OutputMap", normalMap );
			bake.Attributes.Set( "HeightScale", 1000.0f );
			bake.Attributes.Set( "UnitsPerTexel", 32.0f );
			bake.Attributes.Set( "RegionX", regionX );
			bake.Attributes.Set( "RegionY", regionY );
			bake.DispatchCompute( new ComputeShader( "terrain/cs_terrain_normal" ), size - regionX, size - regionY, 1 );
			bake.UavBarrier( normalMap );

			var terrain = new TerrainClipmapSceneObject( world );
			terrain.QueueBake( bake );

			using var color = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "bake colour" );
			using var depth = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.D32FS8 ), "bake depth" );
			using var target = new ViewTarget( color, depth, null );
			using var frame = new BorealisVulkanFrame( borealis );
			using var view = new BorealisVulkanView( borealis ) { Viewport = new Rect( 0, 0, size, size ) };
			frame.Adopt( target, new GpuViewConstants { ViewportMaxZ = 1.0f } );

			// The scene's custom objects draw redrawn every frame (MeshRenderFeature); the terrain's draw runs the bake first
			using ( frame.Begin( view ) )
			using ( RedrawnEveryFrame.Begin() )
				terrain.RunQueuedBake();

			frame.End();
			frame.Release();
			borealis.Device.WaitIdle();

			var normals = new ushort[size * size * 2];
			normalMap.GetPixels<ushort>( (0, 0, size, size), 0, 0, normals.AsSpan(), ImageFormat.RG1616 );

			// Flat ground: the normal points straight up, x and y 0, stored as 0.5
			Assert.AreEqual( 0.5f, normals[(8 * size + 8) * 2] / 65535.0f, 0.01f, "the bake wrote x (0 is the map it was made with)" );
			Assert.AreEqual( 0.5f, normals[(8 * size + 8) * 2 + 1] / 65535.0f, 0.01f, "the bake wrote y" );
			Assert.AreEqual( 0.5f, normals[(regionY * size + regionX) * 2] / 65535.0f, 0.01f, "from the region's first texel" );
			if ( regionX > 0 ) Assert.AreEqual( 0, normals[(regionY * size + regionX - 1) * 2], "and none before it" );
			Assert.IsNull( terrain.TakeBake(), "taken once" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			world.Delete();
			RenderBackend.SetDefault( previous );
		}
	}
}
