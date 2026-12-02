using Borealis;
using Borealis.Backend;
using Sandbox.Tasks;
using GpuViewConstants = Borealis.Gpu.ViewConstants;
using Float4 = System.Numerics.Vector4;

namespace EngineTests;

/// <summary>
/// The view and lighting globals an old <c>.shader</c> reads (<c>PerViewConstantBuffer_t</c> through <c>common.fxc</c>, and the
/// view environment's blocks through <c>common/ViewEnvironment.hlsl</c>: wind, light counts and ambient light, the sun, the
/// cluster grid, fog) are what the C# side set for the view, both in a camera's stage inside the frame and in its steps
/// over the frame (post processing), as native's hook layers read their view's. The camera's attributes reach both.
/// </summary>
[TestClass, DoNotParallelize]
public class BorealisGpuViewGlobalsTest
{
	const string Compute = """
		HEADER
		{
			Description = "Copies the view globals a legacy shader reads into a buffer";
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
			#include "common/ViewEnvironment.hlsl"

			RWStructuredBuffer<float4> Seen < Attribute( "ViewGlobalsSeen" ); >;
			float4 CameraValue < Attribute( "ViewGlobalsCamera" ); >;

			[numthreads( 1, 1, 1 )]
			void MainCs()
			{
				Seen[0] = float4( g_vCameraPositionWs, g_flTime );
				Seen[1] = float4( g_vInvViewportSize, g_flNearPlane, g_flFarPlane );
				Seen[2] = g_vWindDirection;
				Seen[3] = float4( NumLights );
				Seen[4] = AmbientLightColor;
				Seen[5] = g_DirectionalLightColor;
				Seen[6] = g_DirectionalLightDirection;
				Seen[7] = ClusterCounts;
				Seen[8] = ClusterZParams;
				Seen[9] = ClusterScreenParams;
				Seen[10] = FogControl;
				Seen[11] = CameraValue;
			}
		}
		""";

	static readonly string[] Rows =
	[
		"g_vCameraPositionWs, g_flTime", "g_vInvViewportSize, g_flNearPlane, g_flFarPlane", "g_vWindDirection", "NumLights",
		"AmbientLightColor", "g_DirectionalLightColor", "g_DirectionalLightDirection", "ClusterCounts", "ClusterZParams",
		"ClusterScreenParams", "FogControl", "the camera's attribute",
	];

	[TestMethod]
	public unsafe void ALegacyShaderReadsTheViewGlobalsTheViewSet()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisGpuRenderBackend.Create( validation: true );
		var previousBackend = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			var compute = new ComputeShader( AsyncPump.RunSynchronously( () => Shader.CompileAsync( Compute ) ) );
			using var inStage = new Sandbox.GpuBuffer<Float4>( Rows.Length );
			using var overFrame = new Sandbox.GpuBuffer<Float4>( Rows.Length );
			inStage.SetData( new Float4[Rows.Length] );
			overFrame.SetData( new Float4[Rows.Length] );

			const int size = 16;
			using var color = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "view globals colour" );
			using var depth = borealis.Services.CreateTexture( TextureDesc.Target( size, size, TextureFormat.D32FS8 ), "view globals depth" );
			using var target = new ViewTarget( color, depth );
			using var context = new BackendContext( borealis.Services, null );
			using var frame = new BorealisGpuFrame( borealis );
			using var view = new BorealisGpuView( borealis ) { Viewport = new Rect( 0, 0, size, size ) };

			// What the C# side sets for the view: its constants, and each block of its environment from the struct that fills it
			var constants = new GpuViewConstants
			{
				CameraPositionWs = new( 10, 20, 30 ),
				Time = 12.5f,
				InvViewportSize = new( 1.0f / size, 1.0f / size ),
				NearPlane = 5,
				FarPlane = 20000,
				ViewportMaxZ = 1,
			};
			var config = new Borealis.Gpu.ViewEnvironment.LightingConfigData { AmbientLightColor = new( 0.1f, 0.2f, 0.3f, 0.5f ) };
			config.NumLights[0] = 3;
			config.NumLights[1] = 1;
			config.NumLights[2] = 2;
			config.NumLights[3] = 4;
			var sun = new Borealis.Shadows.GPUDirectionalLight { Color = new( 2, 1.5f, 1, 0.75f ), Direction = new( 0, 0.6f, -0.8f, 0 ) };
			var clusters = new Borealis.Features.LightBinnerFeature.ClusterConstants
			{
				Counts = new( 24, 16, 48, 24 * 16 * 48 ),
				InvCounts = new( 1 / 24.0f, 1 / 16.0f, 1 / 48.0f, 0 ),
				ZParams = new( 6.5f, -10.5f, 5, 20000 ),
				ScreenParams = new( size, size, 1.0f / size, 1.0f / size ),
				Capacities = new( 4, 2, 4, 1 ),
			};

			context.Begin();
			context.SetConstants( "PerViewConstantBufferVR_t", new Borealis.Gpu.ViewEnvironment.ViewConstantsVRData { WindDirection = new( 0.5f, 0.25f, 0, 3 ) } );
			context.SetConstants( "ViewLightingConfigV2", config );
			context.SetConstants( "DirectionalLightCB", sun );
			context.SetConstants( "ClusteredLightingConstants", clusters );
			context.SetConstants( "FogConstants", new Borealis.Gpu.FogConstants { Control = new( 1, 0.9f, 1, 0.25f ) } );
			context.WriteViewSet();

			var camera = RenderAttributes.CreateManaged();
			camera.Set( "ViewGlobalsCamera", new Vector4( 7, 8, 9, 10 ) );

			// A camera's stage inside the frame, then its post processing over the frame
			frame.RunStage( new StageTarget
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
			}, constants, view, first: false, () => Copy( compute, inStage ), camera );
			context.Submit();

			frame.Adopt( target, constants );
			using ( frame.Begin( view, depth: false, camera, context ) ) Copy( compute, overFrame );
			frame.End();
			frame.Release();
			borealis.Device.WaitIdle();

			var expected = new Float4[]
			{
				new( 10, 20, 30, 12.5f ), new( 1.0f / size, 1.0f / size, 5, 20000 ), new( 0.5f, 0.25f, 0, 3 ), new( 3, 1, 2, 4 ),
				new( 0.1f, 0.2f, 0.3f, 0.5f ), new( 2, 1.5f, 1, 0.75f ), new( 0, 0.6f, -0.8f, 0 ), new( 24, 16, 48, 24 * 16 * 48 ),
				new( 6.5f, -10.5f, 5, 20000 ), new( size, size, 1.0f / size, 1.0f / size ),
				new( 1, 0.9f, 1, 0.25f ), new( 7, 8, 9, 10 ),
			};
			foreach ( var (buffer, where) in new[] { (inStage, "in a stage inside the frame"), (overFrame, "in post processing over the frame") } )
			{
				var seen = new Float4[Rows.Length];
				buffer.GetData<Float4>( seen );
				for ( int i = 0; i < Rows.Length; i++ )
					Assert.IsTrue( Float4.Distance( expected[i], seen[i] ) < 1e-4f, $"{where}: {Rows[i]} is {seen[i]}, set as {expected[i]}" );
			}

			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previousBackend );
		}

		// As a command list's dispatch: the block's attributes under it, the buffer it writes among them
		static void Copy( ComputeShader compute, Sandbox.GpuBuffer<Float4> into )
		{
			Graphics.Attributes.Set( "ViewGlobalsSeen", into );
			compute.DispatchWithAttributes( Graphics.Attributes, 1, 1, 1 );
		}
	}
}
