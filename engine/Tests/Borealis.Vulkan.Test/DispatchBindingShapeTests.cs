using Borealis;
using Borealis.Backend;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// A compute dispatch given a texture of another shape than the one it samples reads the default of its own, as a draw does,
/// and says so once: a map's baked fog volume missing from its package loads as a 2D placeholder, which volumetric fog's
/// <c>Texture3D</c> read as a 2D view every frame (validation: the view type isn't the image's dimension; a DXRP city).
/// </summary>
[TestClass]
[DoNotParallelize]
public class DispatchBindingShapeTests : RenderGpuTest
{
	sealed class NoStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
	}

	[TestMethod]
	public void AMissingFogBakeReadsAVolume()
	{
		var (checks, report) = (ShaderDrawer.CheckBindingsByDefault, BindingChecks.DefaultReport);
		var said = new List<string>();
		ShaderDrawer.CheckBindingsByDefault = true;
		BindingChecks.DefaultReport = m =>
		{
			lock ( said ) said.Add( m );
		};

		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 64, 64 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Missing fog bake test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.FogVolumes.Add( new FogVolume { Bounds = new BBox( new Vector3( -4000 ), new Vector3( 4000 ) ), Strength = 0.15f, Exponent = 1 } );
			var fog = world.Lighting.VolumetricFog;
			fog.Enabled = true;
			fog.Scattering = 1;
			fog.BakedIndirectTexture = backend.HoldTexture( $"maps/missing{Guid.NewGuid():N}/lightmaps/fog_irradiance_volume.vtex" );

			var view = new RenderView { Name = "Missing fog bake test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, 64, 64 ) };
			view.Rotation = Rotation.LookAt( Vector3.Forward );
			for ( int i = 0; i < 2; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target, new NoStages() );
			}

			Device.WaitIdle();
			Assert.IsTrue( system.Fog.Active, "the fog ran" );
			lock ( said ) Assert.AreEqual( 1, said.Count( s => s.Contains( "is a Texture3D and was given", StringComparison.Ordinal ) ), string.Join( "\n", said ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			ShaderDrawer.CheckBindingsByDefault = checks;
			BindingChecks.DefaultReport = report;
		}
	}
}
