using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A vertex-lit draw's ambient (<c>AmbientLight::FromEnvMapProbe</c> in its vertex stage, as BoBiCo's shaders light) on a
/// device without wave operations in vertex shaders (<see cref="PassModules.VertexWaves"/> off): each vertex walks its own
/// cluster and reads its own probe's cube, so the corners of one draw inside a red probe and a green one are red and green.
/// Where the stage has wave operations the same draw takes the same colours.
/// </summary>
[TestClass]
[DoNotParallelize]
public class VertexAmbientTests : RenderGpuTest
{
	const int Width = 160, Height = 120;

	const string Source = """
		HEADER
		{
			Description = "Vertex ambient test";
			DevShader = true;
		}

		FEATURES
		{
			#include "common/features.hlsl"
		}

		MODES
		{
			Forward();
			Depth( S_MODE_DEPTH );
		}

		COMMON
		{
			#include "common/shared.hlsl"
		}

		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};

		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
			float3 vVertexAmbient : TEXCOORD14;
		};

		VS
		{
			#include "common/vertex.hlsl"
			#include "sbox/classes/ambient_light.slangh"

			PixelInput MainVs( VertexInput i )
			{
				// The world position before FinalizeVertex makes it relative to the lighting offset
				PixelInput o = ProcessVertex( i );
				float3 vPositionWs = o.vPositionWs.xyz;
				float2 vNdc = o.vPositionPs.xy / o.vPositionPs.w;
				float4 vPositionSs = float4( float2( vNdc.x * 0.5 + 0.5, 0.5 - vNdc.y * 0.5 ) * g_vViewportSize + g_vViewportOffset, o.vPositionPs.z / o.vPositionPs.w, 1.0 / o.vPositionPs.w );
				o.vVertexAmbient = AmbientLight::FromEnvMapProbe( vPositionWs, vPositionSs, normalize( o.vNormalWs ) );
				return FinalizeVertex( o );
			}
		}

		PS
		{
			#include "common/pixel.hlsl"

			float4 MainPs( PixelInput i ) : SV_Target0
			{
				return float4( i.vVertexAmbient, 1 );
			}
		}
		""";

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void EachVertexTakesItsOwnProbesAmbient( bool vertexWaves )
	{
		// Lavapipe has no wave operations in vertex shaders: the device itself draws without them there
		if ( vertexWaves && !Device.Capabilities.VertexWaveOps ) Assert.Inconclusive( "The device has no wave operations in vertex shaders" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-vertex-ambient-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		var errors = new List<string>();
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			backend.Content.Add( folder );
			backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
			backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
			backend.Passes.VertexWaves = vertexWaves;
			backend.Passes.Error = errors.Add;
			backend.Shaders.Unloaded = errors.Add;
			File.WriteAllText( Path.Combine( folder, "shaders", "vertex_ambient.shader" ), Source );
			var shader = backend.Shaders.Load( "shaders/vertex_ambient.shader" );
			Assert.IsNotNull( shader, "the test shader loads by its module" );

			using var red = SolidCube( backend, 1, 0, 0 );
			using var green = SolidCube( backend, 0, 1, 0 );
			using var material = new BackendMaterial( "Vertex ambient", shader, null, null );
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Vertex ambient test" );

			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = new Color( 0, 0, 0, 0 );

			// Two probes side by side along x, a floor across both: its -x corners in the red one, its +x corners in the green.
			// Every corner in view (x = +-250 of the +-300 it sees), so no vertex's cluster is found from off the screen
			world.Add( new EnvMapObject( red, new BBox( new Vector3( -400, -400, -200 ), new Vector3( 0, 400, 200 ) ), new Transform( Vector3.Zero ) ) { Feathering = 1 } );
			world.Add( new EnvMapObject( green, new BBox( new Vector3( 0, -400, -200 ), new Vector3( 400, 400, 200 ) ), new Transform( Vector3.Zero ) ) { Feathering = 1 } );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 0, 0, -50 ), Rotation.Identity, new Vector3( 5, 4, 1 ) ) ) );

			var view = new RenderView { Name = "Vertex ambient test", FieldOfView = 90, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( 0, 0, 300 );
			// Straight down, +y up the screen: the probes' x runs along each row
			view.Rotation = Rotation.LookAt( Vector3.Down, Vector3.Left );

			for ( int frame = 0; frame < 3; frame++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			Device.WaitIdle();
			var (texture, layout) = BackendDevice.Unwrap( target.Color );
			var halfs = ReadBack( texture, layout );
			BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
			var pixels = new float[Width * Height * 4];
			for ( int i = 0; i < pixels.Length; i++ ) pixels[i] = (float)BitConverter.ToHalf( halfs, i * 2 );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );

			// A band just inside each end of the floor's middle row: +x is right on the screen (looking down, +y up), so its -x
			// end is the left one, which takes the red probe's ambient, and its +x end the green one's
			var row = Height / 2;
			var edge = (int)(Width / 2 * (1 - 250f / 300f));
			(float R, float G) Band( int from ) => (Enumerable.Range( from, 6 ).Average( x => pixels[(row * Width + x) * 4] ), Enumerable.Range( from, 6 ).Average( x => pixels[(row * Width + x) * 4 + 1] ));
			var left = Band( edge + 2 );
			var right = Band( Width - edge - 8 );
			TestContext.WriteLine( $"vertex waves {vertexWaves}: -x end {left}, +x end {right}" );
			Assert.IsTrue( left.R > 0.8f && left.G < 0.2f, $"the -x end takes the red probe's ambient ({left})" );
			Assert.IsTrue( right.G > 0.8f && right.R < 0.2f, $"the +x end the green one's ({right})" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A cube of one colour, each face written on its own (a cube's initial data isn't uploaded with it).</summary>
	GpuTexture SolidCube( BackendDevice backend, float r, float g, float b )
	{
		const int Face = 8;
		var cube = backend.CreateTexture( new TextureDesc { Width = Face, Height = Face, Depth = 1, Mips = 1, Samples = 1, Cube = true, Format = TextureFormat.RGBA16161616F }, "Vertex ambient cube" );
		var data = new byte[Face * Face * 8];
		for ( int t = 0; t < Face * Face; t++ )
		{
			BitConverter.TryWriteBytes( data.AsSpan( t * 8 ), (Half)r );
			BitConverter.TryWriteBytes( data.AsSpan( t * 8 + 2 ), (Half)g );
			BitConverter.TryWriteBytes( data.AsSpan( t * 8 + 4 ), (Half)b );
			BitConverter.TryWriteBytes( data.AsSpan( t * 8 + 6 ), (Half)1 );
		}

		for ( int face = 0; face < 6; face++ ) Device.WriteTexture( BackendDevice.Unwrap( cube ).Texture, data, 0, face );
		BackendDevice.SetLayout( cube, ImageLayout.ShaderRead );
		return cube;
	}
}
