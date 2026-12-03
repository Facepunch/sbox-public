using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// What a creator sets on lights and probes reaches the picture: a probe's Sphere or Box projection, and a cluster that
/// holds more lights than it fits shows in the light views.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ClusterInspectorTests : RenderGpuTest
{
	const int Width = 160, Height = 120;

	const string MirrorSurface = """
		import sbox.surface.v1;

		public struct ProjectionMirror : ISurface
		{
			public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
			{

				o.Albedo = 1;
				o.Metalness = 1;
				o.Roughness = 0;

			}
		}
		""";

	/// <summary>
	/// Draws with a mirror material (so a floor is its reflection) and a cube whose faces <paramref name="texel"/> fills
	/// (face, direction of the texel's centre as the GPU looks it up).
	/// </summary>
	void WithMirror( Func<int, Vector3, Half[]> texel, Action<BackendDevice, GpuMaterial, GpuTexture> draw )
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-projection-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var mirror = Path.Combine( folder, "projection_mirror.shader" );
			File.WriteAllText( mirror, MirrorSurface );
			var material = backend.Surfaces.CreateMaterial( mirror, null, new Dictionary<string, float[]>() );
			Assert.IsNotNull( material, string.Join( "\n", errors ) );

			// A cube's initial data isn't uploaded with it: each face written on its own
			const int Face = 64;
			using var cube = backend.CreateTexture( new TextureDesc { Width = Face, Height = Face, Depth = 1, Mips = 1, Samples = 1, Cube = true, Format = TextureFormat.RGBA16161616F }, "Projection test cube" );
			for ( int face = 0; face < 6; face++ )
			{
				var data = new byte[Face * Face * 8];
				for ( int t = 0; t < Face; t++ )
				{
					for ( int u = 0; u < Face; u++ )
					{
						var values = texel( face, CubeDirection( face, (u + 0.5f) / Face * 2 - 1, (t + 0.5f) / Face * 2 - 1 ) );
						for ( int c = 0; c < 4; c++ ) BitConverter.TryWriteBytes( data.AsSpan( ((t * Face + u) * 4 + c) * 2 ), values[c] );
					}
				}

				Device.WriteTexture( BackendDevice.Unwrap( cube ).Texture, data, 0, face );
			}

			BackendDevice.SetLayout( cube, ImageLayout.ShaderRead );
			draw( backend, material, cube );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>The direction through a cube face's texel at (s, t) in -1..1, Vulkan's face order and orientation.</summary>
	static Vector3 CubeDirection( int face, float s, float t ) => (face switch
	{
		0 => new Vector3( 1, -t, -s ),
		1 => new Vector3( -1, -t, s ),
		2 => new Vector3( s, 1, t ),
		3 => new Vector3( s, -1, -t ),
		4 => new Vector3( s, -t, 1 ),
		_ => new Vector3( -s, -t, -1 ),
	}).Normal;

	/// <summary>A frame of a mirror floor under a probe, from straight above (or nearly) a point of it.</summary>
	float[] MirrorFrame( BackendDevice backend, GpuMaterial material, GpuTexture cube, BBox probe, float feathering, EnvMapProjection projection, Vector3 floor, Vector3 floorScale, float height, Rotation look, string name )
	{
		using var system = new RenderSystem { ParallelRecording = false };
		using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Projection test" );
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Lighting.SunShadowCascades = 0;
		world.Lighting.AmbientColor = new Color( 0, 0, 0, 0 );
		world.Add( new EnvMapObject( cube, probe, new Transform( Vector3.Zero ) ) { Projection = projection, Feathering = feathering } );
		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( floor - new Vector3( 0, 0, 50 * floorScale.z ), Rotation.Identity, floorScale ) ) );

		var view = new RenderView { Name = "Projection test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
		view.Position = floor + new Vector3( 0, 0, height );
		view.Rotation = look;
		return Draw( backend, system, world, view, target, name );
	}

	/// <summary>The mean colour of a few pixels around (x, y).</summary>
	static Vector3 Patch( float[] pixels, int x, int y, int half = 2 )
	{
		var sum = Vector3.Zero;
		for ( int j = y - half; j <= y + half; j++ )
		{
			for ( int i = x - half; i <= x + half; i++ ) sum += new Vector3( pixels[(j * Width + i) * 4], pixels[(j * Width + i) * 4 + 1], pixels[(j * Width + i) * 4 + 2] );
		}

		return sum / ((2 * half + 1) * (2 * half + 1));
	}

	/// <summary>
	/// A long box probe with a colour per cube face (+X red, -X green, +Y blue, -Y yellow, +Z cyan, -Z magenta), reflected by
	/// a mirror floor off its centre seen from above: the floor in front reflects up, past the box's top near its +X wall,
	/// where box projection reaches the +X face, and to the sphere's top, where sphere projection reaches +Z. A probe saved
	/// before projection was drawn (EnvmapProbe v2) is a Box one, so it reflects as it always did.
	/// </summary>
	[TestMethod]
	public void SphereAndBoxProjectionsReachTheirFaces()
	{
		Vector3[] faces = [new( 1, 0, 0 ), new( 0, 1, 0 ), new( 0, 0, 1 ), new( 1, 1, 0 ), new( 0, 1, 1 ), new( 1, 0, 1 )];
		WithMirror( ( face, _ ) => [(Half)faces[face].x, (Half)faces[face].y, (Half)faces[face].z, (Half)1], ( backend, material, cube ) =>
		{
			var probe = new BBox( new Vector3( -800, -150, -150 ), new Vector3( 800, 150, 150 ) );
			float[] Frame( EnvMapProjection projection ) => MirrorFrame( backend, material, cube, probe, 0.25f, projection, new Vector3( 450, 0, -95 ), new Vector3( 3, 2, 0.1f ),
				195, Rotation.LookAt( new Vector3( 0.05f, 0, -1 ) ), $"projection-{projection}".ToLowerInvariant() );

			var box = Patch( Frame( EnvMapProjection.Box ), Width / 2, Height * 7 / 8 );
			var sphere = Patch( Frame( EnvMapProjection.Sphere ), Width / 2, Height * 7 / 8 );
			TestContext.WriteLine( $"patch: box {box}, sphere {sphere}" );
			Assert.IsTrue( box.x > 0.3f && box.y < 0.1f * box.x && box.z < 0.1f * box.x, $"box projection reaches the +X face, red ({box})" );
			Assert.IsTrue( sphere.y > 0.3f && sphere.z > 0.3f && sphere.x < 0.1f * sphere.y, $"sphere projection reaches the +Z face, cyan ({sphere})" );
		} );
	}

	/// <summary>
	/// A sphere probe's feathering past its sphere, beyond a corner of its box: the floor there reflects straight up, and the
	/// lookup goes from the point taken back onto the sphere, out of the sphere ahead of it. The cube holds each texel's own
	/// direction, so the floor shows the direction looked up: as the CPU's sphere projection from the clamped point, not as
	/// from the point itself (6.6 degrees off: the ray misses the sphere, and the old lookup took the point behind).
	/// </summary>
	[TestMethod]
	public void SphereProjectionPastTheSphereLooksAhead()
	{
		WithMirror( ( _, direction ) => [(Half)Math.Max( direction.x, 0 ), (Half)Math.Max( direction.y, 0 ), (Half)Math.Max( direction.z, 0 ), (Half)1], ( backend, material, cube ) =>
		{
			var probe = new BBox( new Vector3( -200 ), new Vector3( 200 ) );
			var point = new Vector3( 320, 240, -50 );
			var pixels = MirrorFrame( backend, material, cube, probe, 300, EnvMapProjection.Sphere, point, new Vector3( 0.4f, 0.4f, 0.1f ), 150, Rotation.From( 90, 0, 0 ), "projection-past-sphere" );
			var seen = Patch( pixels, Width / 2, Height / 2, 1 );
			Assert.IsTrue( seen.Length > 0.1f, $"the floor reflects the probe ({seen})" );
			seen = seen.Normal;

			// The sphere through the box's corners about its centre, the ray straight up
			var radius = probe.Size.Length / 2;
			var up = Vector3.Up;
			var clamped = point.Normal * radius;
			var b = Vector3.Dot( clamped, up );
			var ahead = (clamped + up * (-b + MathF.Sqrt( b * b ))).Normal;
			var c = point.LengthSquared - radius * radius;
			var bp = Vector3.Dot( point, up );
			var behind = (point + up * (bp * bp - c < 0 ? -bp : -bp + MathF.Sqrt( bp * bp - c ))).Normal;

			static float Degrees( Vector3 a, Vector3 d ) => MathF.Acos( Math.Clamp( Vector3.Dot( a, d ), -1, 1 ) ) * 180 / MathF.PI;
			TestContext.WriteLine( $"looked up {seen}: {Degrees( seen, ahead ):F2} degrees from ahead {ahead}, {Degrees( seen, behind ):F2} from the old {behind}" );
			Assert.IsTrue( Degrees( seen, ahead ) < 2, $"the lookup is the clamped point's ({Degrees( seen, ahead ):F2} degrees off)" );
			Assert.IsTrue( Degrees( seen, behind ) > 4, "and not the point's own" );
		} );
	}

	/// <summary>
	/// The Clustered Light Culling view (<c>ToolsVisMode</c> 50) stripes magenta where a cluster dropped lights or probes for
	/// want of room, at exactly its capacity: 65 lights reaching one box overflow its clusters' 64, 64 don't; 33 probes
	/// around it overflow their 32, 32 don't.
	/// </summary>
	[TestMethod]
	public void OverflowingClustersShowInTheLightView()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var material = backend.LoadMaterial( "materials/default.vmat" );
			int Striped( int lights, int probes )
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Overflow test" );
				var world = new RenderWorld();
				world.Lighting.SunShadowCascades = 0;
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 300, 0, 0 ) ) ) );
				for ( int i = 0; i < lights; i++ )
					world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 150, i % 10 * 4 - 20, i / 10 * 4 - 14 ) ) ) { Radius = 1000, CastShadows = false, Color = new Color( 0.01f, 0.01f, 0.01f ) } );
				for ( int i = 0; i < probes; i++ )
					world.Add( new EnvMapObject( null, new BBox( new Vector3( -400 - i ), new Vector3( 400 + i ) ), new Transform( new Vector3( 300, 0, 0 ) ) ) );

				var view = new RenderView { Name = "Overflow test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ), ToolsVisMode = 50 };
				view.Rotation = Rotation.LookAt( Vector3.Forward );
				var pixels = Draw( backend, system, world, view, target, $"overflow-{lights}-{probes}" );

				var striped = 0;
				for ( int p = 0; p < Width * Height; p++ )
				{
					if ( pixels[p * 4] > 0.95f && pixels[p * 4 + 1] < 0.05f && pixels[p * 4 + 2] > 0.95f ) striped++;
				}

				return striped;
			}

			var counts = new[] { (64, 0), (65, 0), (0, 32), (0, 33) }.Select( c => (c, Striped( c.Item1, c.Item2 )) ).ToArray();
			foreach ( var ((lights, probes), striped) in counts ) TestContext.WriteLine( $"{lights} lights, {probes} probes: {striped} striped pixels" );
			Assert.AreEqual( 0, counts[0].Item2, "64 lights fit every cluster" );
			Assert.IsTrue( counts[1].Item2 > 200, $"65 lights overflow the box's clusters ({counts[1].Item2} striped pixels)" );
			Assert.AreEqual( 0, counts[2].Item2, "32 probes fit every cluster" );
			Assert.IsTrue( counts[3].Item2 > 200, $"33 probes overflow the box's clusters ({counts[3].Item2} striped pixels)" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Three frames, the last as linear RGBA floats, saved as a PNG.</summary>
	float[] Draw( BackendDevice backend, RenderSystem system, RenderWorld world, RenderView view, ViewTarget target, string name )
	{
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
		var rgba = new byte[pixels.Length];
		for ( int i = 0; i < pixels.Length; i++ )
		{
			pixels[i] = (float)BitConverter.ToHalf( halfs, i * 2 );
			rgba[i] = i % 4 == 3 ? (byte)255 : (byte)Math.Clamp( MathF.Pow( Math.Max( pixels[i], 0 ), 1 / 2.2f ) * 255 + 0.5f, 0, 255 );
		}

		Save( rgba, Width, Height, $"cluster-inspector-{name}" );
		return pixels;
	}
}
