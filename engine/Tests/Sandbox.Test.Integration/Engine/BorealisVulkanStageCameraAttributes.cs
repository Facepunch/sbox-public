using Borealis;
using Borealis.Backend;
using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;
using Sandbox.Tasks;

namespace EngineTests;

/// <summary>
/// A camera's stages inside Borealis's frame on a Borealis.Vulkan device draw and dispatch with the camera's attributes
/// (<c>SceneCamera.Attributes</c>, with what <c>Scene.RenderAttributes</c> set) under their own, as native's hook layers
/// draw with their view's.
/// </summary>
[TestClass, DoNotParallelize]
public class BorealisVulkanStageCameraAttributesTest
{
	/// <summary>
	/// A game's own compute, in old <c>.shader</c> text as a package ships it, writing a buffer it names by attribute: what
	/// RUN IT AGAIN's light clusters are (<c>comp_cluster_ltc</c> in a command list at <c>AfterDepthPrepass</c>, their
	/// buffers and light count set on <c>Scene.RenderAttributes</c>, then read by its world's pixel shader).
	/// </summary>
	const string Compute = """
		HEADER
		{
			Description = "A package's compute, writing a buffer the scene's attributes name";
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

			RWStructuredBuffer<uint> StageWritten < Attribute( "StageWritten" ); >;
			uint StageValue < Attribute( "StageValue" ); >;

			[numthreads( 8, 1, 1 )]
			void MainCs( uint3 id : SV_DispatchThreadID )
			{
				StageWritten[id.x] = StageValue + id.x;
			}
		}
		""";

	/// <summary>
	/// RUN IT AGAIN's world was lit by nothing: its cluster compute ran at <c>AfterDepthPrepass</c> without the scene's
	/// attributes, so it wrote no buffer of the game's, and the world's lights read empty clusters.
	/// </summary>
	[TestMethod]
	public void AStagesComputeWritesTheBufferTheScenesAttributesName()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previousBackend = RenderBackend.Default;
		var previousHost = RenderHost.Current;
		RenderBackend.SetDefault( borealis );
		RenderHost.Current = new BackendRenderHost( borealis.Services );
		var scene = new Scene();
		try
		{
			var shader = AsyncPump.RunSynchronously( () => Shader.CompileAsync( Compute ) );
			var compute = new ComputeShader( shader );
			using var written = new Sandbox.GpuBuffer<uint>( 8 );
			written.SetData( new uint[8] );

			SceneCamera view;
			using ( scene.Push() )
			{
				// What the game sets on its scene, and its cluster list on the camera, as RUN IT AGAIN does
				scene.RenderAttributes.Set( "StageWritten", written );
				scene.RenderAttributes.Set( "StageValue", 40 );
				var clusters = new CommandList( "clusters" );
				clusters.DispatchCompute( compute, 8, 1, 1 );
				var camera = scene.CreateObject().Components.Create<CameraComponent>();
				camera.AddCommandList( clusters, Stage.AfterDepthPrepass );
				camera.InitializeRendering();
				view = camera.SceneCamera;
			}

			const int size = 16;
			using var color = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "stage colour" );
			using var depth = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.D32FS8 ), "stage depth" );
			using var context = new BackendContext( borealis.Services, null );
			using var system = new RenderSystem();
			using var frame = new BorealisVulkanFrame( borealis );
			using var gpuView = new BorealisVulkanView( borealis );
			using var stages = new GpuCameraStages
			{
				Camera = view,
				System = system,
				Frame = frame,
				View = gpuView,
				Run = static ( camera, stage ) => camera.OnRenderStageHook( stage, camera ),
			};

			context.Begin();
			stages.Render( RenderStage.AfterDepthPrepass, new StageTarget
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

			var read = new uint[8];
			written.GetData<uint>( read );
			CollectionAssert.AreEqual( new uint[] { 40, 41, 42, 43, 44, 45, 46, 47 }, read, "the stage's compute wrote the buffer the scene's attributes name, with their value" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			scene.Destroy();
			RenderHost.Current = previousHost;
			RenderBackend.SetDefault( previousBackend );
		}
	}
}
