using Borealis;
using Borealis.Backend;
using Borealis.Features;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

[TestClass]
[DoNotParallelize]
public class ShadowPlanTests : RenderGpuTest
{
	/// <summary>Issue #12948: changing the last local shadow selects a new pipeline, not a new resident plan.</summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ResidentPlansSurviveShadowChanges( bool precompiled )
	{
		var source = Path.Combine( Fixtures.VfxSourceRoot ?? "", "surface_test_rock.shader" );
		if ( !File.Exists( source ) ) throw Missing.ContentError( "Missing surface_test_rock source" );
		var text = File.ReadAllText( source );
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResident = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		var previous = RenderHost.Current;
		var folder = Directory.CreateTempSubdirectory( "shadow-plans-" );
		try
		{
			// Use the package shader path, not an ISurface whose specialization is selected at draw time.
			var shaders = folder.CreateSubdirectory( "shaders" );
			var path = Path.Combine( shaders.FullName, "plan_rock.shader_c" );
			if ( precompiled )
			{
				var core = Fixtures.Core;
				var compiler = new Borealis.Slang.SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [Path.Combine( core, "shaders" )] )
				{
					CacheFolder = Path.Combine( folder.FullName, "offline" ),
					UseOffline = false
				};
				// Cook the complete module, including the Depth mode absent from embedded program bodies.
				var module = Path.Combine( folder.FullName, "plan_rock.shader" );
				File.WriteAllText( module, Borealis.Slang.PassConverter.ConvertStandalone( text, "plan_rock" ) );
				var log = new List<string>();
				var result = OfflineShaders.CompileArchive( compiler, module, path, folder.FullName, log.Add ).GetAwaiter().GetResult();
				Assert.AreEqual( Borealis.Slang.OfflineResult.Compiled, result, string.Join( "\n", log ) );
			}
			else
			{
				var compiled = ShaderFileTests.Files.Read( "shaders/surface_test_rock.shader" );
				File.WriteAllBytes( path, EmbeddedSourceTests.Outdated( compiled, EmbeddedSourceTests.Embedded( text ) ) );
			}
			backend.Content.Add( folder.FullName );
			backend.Passes.EmbeddedFolder = Path.Combine( folder.FullName, "embedded" );
			backend.Passes.CacheFolder = Path.Combine( folder.FullName, "passes" );
			backend.Passes.CompileInBackground = false;
			var prepared = backend.Passes.CompileMounted( "package", Directory.GetFiles( shaders.FullName ), () => [], world: true, loading: () => true ).GetAwaiter().GetResult();
			Assert.AreEqual( 0, prepared.Failed, prepared.ToString() );
			RenderHost.Current = new BackendRenderHost( backend );
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( 320, 200 ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Shadow plans" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var shader = backend.Shaders.Load( "shaders/plan_rock.shader" );
			Assert.IsNotNull( shader );
			Assert.AreEqual( precompiled, shader.Outdated is null, "Loaded the requested package format" );
			var material = (BackendMaterial)backend.CreateMaterial( "Plan rock", shader );
			BackendTexture Texel( string name, byte[] rgba ) => (BackendTexture)backend.CreateTexture(
				new TextureDesc { Width = 1, Height = 1, Depth = 1, Mips = 1, Samples = 1, Format = TextureFormat.RGBA8888, Data = rgba }, name );
			material.SetTexture( "g_tColor", Texel( "White", [255, 255, 255, 255] ) );
			material.SetTexture( "g_tNormal", Texel( "Flat", [128, 128, 255, 255] ) );
			material.SetTexture( "g_tRma", Texel( "Matte", [200, 0, 255, 255] ) );
			material.Set( "g_vTint", [1, 1, 1] );
			Assert.IsTrue( backend.TakesResident( material ), "Package shader must support resident draws" );
			var (mesh, fragments) = GpuDrivenTests.Boxes( backend, material, 0 );
			world.Add( new AggregateObject( mesh, fragments ) { IsStatic = true } );

			// A floor at z = 0 under the boxes to receive their shadows
			var floor = new List<MeshVertex>();
			var floorIndices = new List<uint>();
			GpuDrivenTests.Box( floor, floorIndices, new Vector3( 0, 0, -600 ), 600 );
			var floorMesh = BackendMesh.Create( backend, floor.ToArray(), floorIndices.ToArray(), material, "Floor" );
			world.Add( new AggregateObject( floorMesh, [new AggregateObject.FragmentDraw
			{
				Transform = Matrix3x4.Identity,
				BoundsMin = new Vector3( -600, -600, -1200 ),
				BoundsMax = new Vector3( 600, 600, 0 ),
				DrawTint = Vector3.One,
				Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)floorIndices.Count, InstanceCount = 1 },
			}] )
			{ IsStatic = true } );
			var view = new RenderView { FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, 320, 200 ), Position = new Vector3( -500, -300, 300 ) };
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( 260 ) );
			LightObject Spot( float y )
			{
				var position = new Vector3( -100, y, 300 );
				var light = new LightObject( LightObject.LightKind.Spot, new Transform( position, Rotation.LookAt( -position ) ) )
				{
					Radius = 900,
					ConeOuter = 65,
					Color = new Color( 20, 20, 20 )
				};
				world.Add( light );
				return light;
			}

			var spot = Spot( 180 );
			var other = Spot( -100 );
			var aggregates = system.GetFeature<AggregateRenderFeature>();
			var lights = system.GetFeature<LightBinnerFeature>();
			void Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var maps = 0;
				foreach ( var light in lights.PackedGpuLights ) if ( light.ShadowMapIndex != uint.MaxValue ) maps++;
				Assert.AreEqual( (spot.CastShadows ? 1 : 0) + (other.CastShadows ? 1 : 0), maps, "Actual shadow maps in the view" );
			}

			byte[] Pixels()
			{
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			backend.GpuDrivenResident = false;
			var reference = new Dictionary<(bool Other, bool Spot), byte[]>();
			foreach ( var control in new[] { true, false } )
			{
				other.CastShadows = control;
				foreach ( var casts in new[] { true, false } )
				{
					spot.CastShadows = casts;
					Frame();
					Frame();
					reference[(control, casts)] = Pixels();
				}
				Assert.IsFalse( reference[(control, true)].AsSpan().SequenceEqual( reference[(control, false)] ), "The boxes must cast a visible shadow" );
			}

			backend.GpuDrivenResident = true;
			spot.CastShadows = other.CastShadows = true;
			for ( int i = 0; i < 6; i++ ) Frame();
			// Cooked modules discover specialization inputs when their variants are first drawn.
			Assert.IsTrue( material.Inputs.Specialization.Any( s => s.Name == "NoClusteredLightShadows" ) );
			var list = aggregates.ResidentFor( system.MainPass );
			Assert.IsTrue( list is { Batches.Count: > 0 } );
			var version = list.Version;
			var builds = backend.GpuDrivenPlanBuilds;
			Assert.IsTrue( builds > 0, "Warmup must build resident plans" );
			foreach ( var control in new[] { true, false } )
			{
				other.CastShadows = control;
				Frame();
				for ( int i = 0; i < 6; i++ )
				{
					spot.CastShadows = !spot.CastShadows;
					var state = (control, spot.CastShadows);
					var hits = backend.GpuDrivenPlanHits;
					Frame();
					Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, $"{state}: the change made plans" );
					Assert.IsTrue( backend.GpuDrivenPlanHits > hits, $"{state}: drawn from kept plans" );
					Assert.IsTrue( Pixels().AsSpan().SequenceEqual( reference[state] ), $"{state}: resident and unplanned frames differ" );
					Frame();
					Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, $"{state}: an unchanged frame made plans" );
					Assert.AreSame( list, aggregates.ResidentFor( system.MainPass ) );
					Assert.AreEqual( version, list.Version );
				}
			}
			Assert.AreEqual( 0, Device.ValidationErrors );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previous;
			folder.Delete( true );
		}
	}
}
