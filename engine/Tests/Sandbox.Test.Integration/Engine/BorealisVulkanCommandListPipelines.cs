using System;
using Borealis;
using Borealis.Backend;
using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;
using Sandbox.Tasks;

namespace EngineTests;

/// <summary>
/// A camera's command lists run again every frame, so on Borealis.Vulkan a draw in one whose pipeline isn't made yet has it
/// made on the builders and skips until ready rather than stalling the drawing thread; a dispatch runs in the first frame
/// that asks, and once the builders finish the next frame draws without compiling on the drawing thread.
/// </summary>
[TestClass, DoNotParallelize]
public class BorealisVulkanCommandListPipelinesTest
{
	const string Compute = """
		HEADER
		{
			Description = "A command list's compute, writing a buffer";
		}

		MODES
		{
			Default();
		}

		COMMON
		{
			#include "system.fxc"
		}

		CS
		{
			#include "common.fxc"

			RWStructuredBuffer<uint> ListWritten < Attribute( "ListWritten" ); >;

			[numthreads( 8, 1, 1 )]
			void MainCs( uint3 id : SV_DispatchThreadID )
			{
				ListWritten[id.x] = 70 + id.x;
			}
		}
		""";

	const string Blit = """
		HEADER
		{
			Description = "A command list's blit";
		}

		MODES
		{
			Default();
		}

		COMMON
		{
			#include "system.fxc"
		}

		VS
		{
			#include "common.fxc"

			struct VS_INPUT
			{
				float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
			};

			struct VS_OUTPUT
			{
				float4 vPositionPs : SV_Position;
			};

			VS_OUTPUT MainVs( VS_INPUT i )
			{
				VS_OUTPUT o;
				o.vPositionPs = float4( i.vPositionOs.xy, 0.5, 1.0 );
				return o;
			}
		}

		PS
		{
			#include "common.fxc"

			struct PS_INPUT
			{
				float4 vPositionPs : SV_Position;
			};

			float4 MainPs( PS_INPUT i ) : SV_Target0
			{
				return float4( 0.25, 0.5, 0.75, 1.0 );
			}
		}
		""";

	/// <summary>Counts the pipelines and shader modules made on one thread.</summary>
	sealed class ThreadCompiles( int thread ) : Borealis.Vulkan.IDeviceProfiler
	{
		public int Made;

		public void BeginZone( nint name, uint color )
		{
			if ( Environment.CurrentManagedThreadId == thread && (name == Borealis.Vulkan.Device.PipelineZoneName || name == Borealis.Vulkan.Device.ShaderModuleZoneName) ) Made++;
		}

		public void EndZone() { }
	}

	[TestMethod]
	public void ACommandListsDrawWhosePipelineIsntMadeRunsInItsFirstFrame()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previousBackend = RenderBackend.Default;
		var previousHost = RenderHost.Current;
		var previousWait = CameraComponent.DrawsWaitForPipelines;
		RenderBackend.SetDefault( borealis );
		RenderHost.Current = new BackendRenderHost( borealis.Services );
		CameraComponent.DrawsWaitForPipelines = false;
		borealis.Device.PipelinesOnBuilders = true;
		var scene = new Scene();
		try
		{
			var compute = new ComputeShader( AsyncPump.RunSynchronously( () => Shader.CompileAsync( Compute ) ) );
			var blit = Material.FromShader( AsyncPump.RunSynchronously( () => Shader.CompileAsync( Blit ) ) );
			Assert.IsNotNull( blit, "the blit's material" );
			using var written = new Sandbox.GpuBuffer<uint>( 8 );
			written.SetData( new uint[8] );

			CameraComponent camera;
			using ( scene.Push() )
			{
				scene.RenderAttributes.Set( "ListWritten", written );
				camera = scene.CreateObject().Components.Create<CameraComponent>();
				camera.InitializeRendering();
			}

			const int size = 16;
			using var color = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "list colour" );
			using var depth = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.D32FS8 ), "list depth" );
			using var context = new BackendContext( borealis.Services, null );
			using var system = new RenderSystem();
			using var frame = new BorealisVulkanFrame( borealis );
			using var gpuView = new BorealisVulkanView( borealis );
			using var stages = new GpuCameraStages
			{
				Camera = camera.SceneCamera,
				System = system,
				Frame = frame,
				View = gpuView,
				Run = static ( camera, stage ) => camera.OnRenderStageHook( stage, camera ),
			};

			void Render()
			{
				context.Begin();
				stages.Render( RenderStage.AfterOpaque, new StageTarget
				{
					Context = context,
					Attributes = context.Attributes,
					Color = color,
					Depth = depth,
					Size = new Vector2( size, size ),
					Viewport = new Rect( 0, 0, size, size ),
					MaxZ = 1,
					ColorFormat = TextureFormat.RGBA16161616F,
					Samples = 1,
				} );
				context.Submit();
				borealis.Device.WaitIdle();
			}

			uint[] Read()
			{
				var read = new uint[8];
				written.GetData<uint>( read );
				return read;
			}

			// The frame's own pipelines first, with no list: only the list's are counted after
			Render();
			var list = new CommandList( "pipelines not made" );
			list.DispatchCompute( compute, 8, 1, 1 );
			list.Blit( blit );
			using ( scene.Push() )
			{
				camera.AddCommandList( list, Stage.AfterOpaque );
				camera.InitializeRendering();
			}

			var deferred = borealis.Device.DeferredPipelines;
			Render();
			CollectionAssert.AreEqual( new uint[] { 70, 71, 72, 73, 74, 75, 76, 77 }, Read(), "the first frame ran the dispatch" );
			Assert.IsTrue( borealis.Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ) );
			var after = borealis.Device.DeferredPipelines;
			Assert.IsTrue( after.Made > deferred.Made, $"the blit's pipeline was one the builders make: {deferred} then {after}" );
			Assert.AreEqual( 0, after.Pending );

			// Made: the next frame makes nothing on the thread drawing it and skips nothing
			var compiles = new ThreadCompiles( Environment.CurrentManagedThreadId );
			borealis.Device.Profiler = compiles;
			written.SetData( new uint[8] );
			Render();
			CollectionAssert.AreEqual( new uint[] { 70, 71, 72, 73, 74, 75, 76, 77 }, Read() );
			Assert.AreEqual( 0, compiles.Made );
			Assert.AreEqual( after.SkippedDraws, borealis.Device.DeferredPipelines.SkippedDraws );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			borealis.Device.Profiler = null;
			scene.Destroy();
			CameraComponent.DrawsWaitForPipelines = previousWait;
			RenderHost.Current = previousHost;
			RenderBackend.SetDefault( previousBackend );
		}
	}
}
