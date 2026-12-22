using Borealis;
using Borealis.Backend;
using Borealis.Content;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;
using System.IO;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>Views only need meshlet scratch once a bucket can dispatch meshlet work.</summary>
[TestClass]
[DoNotParallelize]
public class MeshletScratchTests : RenderGpuTest
{
	[TestInitialize]
	public void UseEngineLibrary()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
	}

	static void RequireMeshlets( BackendDevice backend )
	{
		if ( backend.MeshletStore is null || backend.MeshletCullShader is null ) Missing.Content( "meshopt or borealis_meshlet_cull_cs is missing" );
	}

	[TestMethod]
	public void WorkerMakesOnlyTheBaseVisibilityBuffers()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, AsyncModels = true, Meshlets = true };
		RequireMeshlets( backend );
		backend.BeginFrame();
		var view = new object();
		Assert.IsNull( backend.VisibilityFor( view, TextureInfo.RenderTarget( 640, 480, Format.D32Float ) ) );
		Assert.IsTrue( SpinWait.SpinUntil( () => backend.ExistingVisibility( view ) is { Ready: true } && backend.WorkItems.Running == 0, 10_000 ) );
		var state = backend.ExistingVisibility( view );
		Assert.IsNotNull( state );
		Assert.IsTrue( state.Mask.IsValid && state.Compacted.IsValid );
		Assert.IsFalse( state.MeshletStamps.IsValid || state.MeshletJobs.IsValid || state.PrepassCompacted.IsValid || state.PrepassCompacted16.IsValid );
		GC.KeepAlive( view );
	}

	/// <summary>Draw the same boxes as resident meshes and then as an aggregate using the same view.</summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void OnlyTheAggregateNeedsMeshletScratch( bool residentCull )
	{
		using var backend = new BackendDevice( Device )
		{
			GpuDrivenGeometry = true,
			GpuDriven = true,
			GpuDrivenVisibility = true,
			GpuDrivenResidentCull = residentCull,
			Meshlets = true,
			MeshletTasks = false,
			ShadowMeshlets = false
		};
		RequireMeshlets( backend );
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( residentCull && backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 320, 200 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Meshlet scratch" );
			var (world, view, placed, _) = IdsNormalsTests.BoxScene( backend );
			var aggregate = (AggregateObject)world.Objects[0];
			world.Remove( aggregate );
			var boxes = placed.Select( at => new MeshObject( aggregate.Mesh, at ) { IsStatic = true } ).ToArray();
			foreach ( var box in boxes ) world.Add( box );

			byte[] Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			for ( int i = 0; i < 5; i++ ) Frame();
			var ordinary = Frame();
			var state = backend.ExistingVisibility( system.MainPass );
			Assert.IsNotNull( state );
			Assert.IsTrue( state.IdsReady && backend.GpuDrivenPlanHits > 0 );
			if ( residentCull ) Assert.IsTrue( backend.ResidentCullCalls > 0 );
			Assert.IsFalse( state.MeshletStamps.IsValid || state.MeshletJobs.IsValid || state.PrepassCompacted.IsValid || state.PrepassCompacted16.IsValid );
			Assert.AreEqual( 0L, backend.MeshletPasses );

			foreach ( var box in boxes ) world.Remove( box );
			world.Add( aggregate );
			for ( int i = 0; i < 5; i++ ) Frame();
			var grouped = Frame();
			Assert.AreSame( state, backend.ExistingVisibility( system.MainPass ) );
			Assert.IsTrue( state.MeshletStampsCleared && state.MeshletJobs.IsValid && state.PrepassCompacted.IsValid && state.PrepassCompacted16.IsValid );
			Assert.IsTrue( backend.MeshletPasses > 0 );
			Assert.IsTrue( GpuDrivenTests.Same( ordinary, grouped, roundingError: 1f / 2048 ), GpuDrivenTests.Differences( ordinary, grouped ) );
			Assert.AreEqual( 0, Device.ValidationErrors );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
