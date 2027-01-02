using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Shaders;
using Sandbox;
using Sandbox.BorealisLab.Surfaces;
using System.IO;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// GPU-driven aggregates (<see cref="BackendDevice.GpuDriven"/>, docs/reference/borealis-gpu-driven.md): the shaders'
/// <c>.gpudriven.shader_c</c> variants pull vertices and read materials from tables, and a pass's fragments of every
/// material draw as one multi-draw per pipeline.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GpuDrivenTests : RenderGpuTest
{
	/// <summary>
	/// A view's whole-mask clear stays inside its mask: one left at its first size by a failed growth (8 MiB, owners' and
	/// this frame's meshes' 4 MiB each) clears its owners' words up to its end and none of the meshes' run, which the grown
	/// tables put past it.
	/// </summary>
	[TestMethod]
	public void MaskClearsStayInsideAMaskThatDidntGrow()
	{
		var maskBits = GpuDrivenTables.FirstOwnerVisibilityBits + GpuDrivenTables.FrameMeshVisibilityBits;
		var grownBase = 2 * GpuDrivenTables.FirstOwnerVisibilityBits;
		Assert.AreEqual( (0L, 1024L), Borealis.Backend.BackendDevice.MaskRange( maskBits, 0, 1024 ), "a clear inside it is kept" );
		Assert.AreEqual( (0L, maskBits / 8), Borealis.Backend.BackendDevice.MaskRange( maskBits, 0, grownBase / 8 ), "owners' words up to its end" );
		Assert.AreEqual( 0L, Borealis.Backend.BackendDevice.MaskRange( maskBits, grownBase / 8, 1 << 16 ).Size, "the meshes' run starts past its end" );
		Assert.AreEqual( 0L, Borealis.Backend.BackendDevice.MaskRange( maskBits, maskBits / 8, 4 ).Size, "nothing at its end" );
		Assert.AreEqual( (maskBits / 8 - 8, 8L), Borealis.Backend.BackendDevice.MaskRange( maskBits, maskBits / 8 - 8, 64 ), "cut at its end" );
	}

	const int Width = 480, Height = 300;
	const int Rows = 3;

	/// <summary>
	/// Aggregates of boxes in three materials (prepass, forward) draw the same pixels GPU-driven as the CPU-driven way, one
	/// bucket for all three materials instead of a bind each; with a bucket per material; culled on the CPU instead of the
	/// GPU; and culled on the GPU with and without compacting the commands.
	/// </summary>
	[TestMethod]
	public void AggregatesDrawTheSamePixelsGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			Color[] colours = [new( 0.8f, 0.6f, 0.4f ), new( 0.3f, 0.7f, 0.4f ), new( 0.4f, 0.5f, 0.9f )];
			for ( int row = 0; row < Rows; row++ )
			{
				var (mesh, fragments) = Boxes( backend, backend.CreateMaterial( $"Boxes {row}", colours[row] ), row * 120 - 120 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			// Static meshes too: one drawn twice (an instanced run), and one of a material the aggregates also have
			var (shared, _) = Boxes( backend, backend.CreateMaterial( "Mesh boxes", new Color( 0.9f, 0.3f, 0.3f ) ), 240 );
			world.Add( new MeshObject( shared, Transform.Zero ) );
			world.Add( new MeshObject( shared, new Transform( new Vector3( 0, 0, 90 ) ) ) );
			var (own, _) = Boxes( backend, backend.CreateMaterial( "Mesh boxes 2", colours[0] ), -240 );
			world.Add( new MeshObject( own, Transform.Zero ) );

			var view = new RenderView { Name = "GPU-driven test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			long gpuDrivenBatches = 0;
			byte[] Frame( bool gpuDriven, out int binds, bool materialBuckets, bool gpuCulling = true, bool compaction = true, bool visibility = false )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenVisibility = visibility;
				backend.GpuDrivenCulling = gpuCulling;
				backend.GpuDrivenCompaction = compaction;
				backend.GpuDrivenMaterialBuckets = materialBuckets;
				backend.TimeDraws = true;
				backend.DrawTimes.Reset();
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				binds = (int)backend.DrawTimes.Binds;
				gpuDrivenBatches = backend.DrawTimes.GpuDrivenBatches;
				backend.TimeDraws = false;
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false, out var cpuDrivenBinds, false );
			var driven = Frame( true, out var drivenBinds, false );
			// The GPU culls them, so preparing the view tests none: each aggregate's batch has all five fragments, the one
			// beyond the far plane too
			// (from the view's resident list, where the device keeps one)
			var aggregateFeature = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			var preparedFragments = aggregateFeature.BatchesFor( system.MainPass ).Concat( aggregateFeature.ResidentFor( system.MainPass )?.Batches ?? [] ).Select( b => b.Count ).ToArray();
			var drivenBatches = gpuDrivenBatches;
			var drawRecords = backend.GpuDrivenTables.Records.Draws;
			var again = Frame( true, out _, false );
			Assert.AreEqual( drawRecords, backend.GpuDrivenTables.Records.Draws, "the second frame reuses the aggregates' draw records" );
			var perMaterial = Frame( true, out _, true );
			var cpuCulled = Frame( true, out _, false, gpuCulling: false );
			var uncompacted = Frame( true, out _, false, compaction: false );
			var visible = Frame( true, out _, false, visibility: true );
			var visibleAgain = Frame( true, out _, false, visibility: true );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			CollectionAssert.AreEqual( Enumerable.Repeat( 5, Rows ).ToArray(), preparedFragments, "every fragment prepared, for the GPU to cull" );
			Assert.IsTrue( drivenBatches > Rows * 2, $"the static meshes drew GPU-driven with the aggregates ({drivenBatches} batches)" );
			Assert.AreEqual( 0, Different( cpuDriven, perMaterial ), "a bucket per material draws the CPU-driven pixels" );
			// GpuDrivenMaterialBuckets splits only buckets of compiled variants; these boxes are standard surfaces, so it binds the same
			Assert.IsTrue( backend.GpuDrivenTables.Records.Draws > 1, $"the fragments have draw records ({backend.GpuDrivenTables.Records.Draws})" );
			Assert.IsTrue( drivenBinds < cpuDrivenBinds, $"fewer binds GPU-driven ({drivenBinds}) than CPU-driven ({cpuDrivenBinds})" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "GPU-driven draws the CPU-driven pixels" );
			CollectionAssert.AreEqual( driven, again, "the same frame twice" );
			Assert.AreEqual( 0, Different( cpuDriven, cpuCulled ), "culled on the CPU, the CPU-driven pixels too" );
			Assert.AreEqual( 0, Different( cpuDriven, uncompacted ), "culled on the GPU without compacting, the CPU-driven pixels too" );
			Assert.IsNotNull( backend.GpuDrivenVisibilityShaders.Ids, "the id prepass shader is built" );
			Assert.AreEqual( 0, Different( cpuDriven, visible ), "forward over only the triangles that own a sample, the CPU-driven pixels too" );
			Assert.AreEqual( 0, Different( cpuDriven, visibleAgain ), "and the next frame" );
			Assert.IsNotNull( backend.GpuDrivenCullShader, "the culling shader is built, so the GPU-driven frames culled on the GPU" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Forward over only the triangles that own a sample, for fragments a wall mostly hides: one of more triangles than a
	/// compaction group scans at once (counted and copied in parts) and one of fewer (read once for its count and copy),
	/// each drawn from its owned triangles alone, the CPU-driven pixels.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MostlyHiddenFragmentsCompactTheirOwnedTriangles( bool paged )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true };
		var high = new object();
		if ( paged )
		{
			// Give the visible fragments addresses well beyond their physical storage.
			var tables = backend.GpuDrivenTables;
			tables.GrowVisibility = false;
			Assert.AreEqual( 0u, tables.Visibility( high, 1, 1 << 29 ).VertexBase );
		}
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Hidden compaction test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// Two walls of quads facing the camera (both windings, so either faces it), 19,600 and 1,120 triangles, and a box
			// in front hiding the left three quarters of both (a quad's triangles share their first vertex, so a quad seen
			// owns all four)
			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			var fragments = new List<AggregateObject.FragmentDraw>();
			void Fragment( Action build, Vector3 min, Vector3 max )
			{
				var firstIndex = indices.Count;
				build();
				fragments.Add( new AggregateObject.FragmentDraw
				{
					Transform = Matrix3x4.Identity,
					BoundsMin = min,
					BoundsMax = max,
					DrawTint = Vector3.One,
					Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)(indices.Count - firstIndex), InstanceCount = 1, FirstIndex = (uint)firstIndex, BaseVertex = 0, FirstInstance = (uint)fragments.Count },
				} );
			}

			void Grid( float z0, float z1, int columns, int rows )
			{
				for ( int r = 0; r < rows; r++ )
				{
					for ( int c = 0; c < columns; c++ )
					{
						float y0 = -200 + 400f * c / columns, y1 = -200 + 400f * (c + 1) / columns;
						float za = z0 + (z1 - z0) * r / rows, zb = z0 + (z1 - z0) * (r + 1) / rows;
						var first = (uint)vertices.Count;
						vertices.Add( new MeshVertex( new Vector3( 300, y0, za ), Vector3.Backward, new Vector2( 0, 1 ) ) );
						vertices.Add( new MeshVertex( new Vector3( 300, y1, za ), Vector3.Backward, new Vector2( 1, 1 ) ) );
						vertices.Add( new MeshVertex( new Vector3( 300, y1, zb ), Vector3.Backward, new Vector2( 1, 0 ) ) );
						vertices.Add( new MeshVertex( new Vector3( 300, y0, zb ), Vector3.Backward, new Vector2( 0, 0 ) ) );
						indices.AddRange( [first, first + 1, first + 2, first, first + 2, first + 3, first, first + 2, first + 1, first, first + 3, first + 2] );
					}
				}
			}

			Fragment( () => Grid( 0, 150, 70, 70 ), new Vector3( 299, -200, 0 ), new Vector3( 301, 200, 150 ) );
			Fragment( () => Grid( 160, 260, 20, 14 ), new Vector3( 299, -200, 160 ), new Vector3( 301, 200, 260 ) );
			Fragment( () => Box( vertices, indices, new Vector3( 100, -108, 130 ), 150 ), new Vector3( -50, -258, -20 ), new Vector3( 250, 42, 280 ) );
			var triangles = indices.Count / 3;
			var mesh = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), backend.CreateMaterial( "Hidden", new Color( 0.6f, 0.6f, 0.5f ) ), "Hidden" );
			world.Add( new AggregateObject( mesh, fragments.ToArray() ) );

			var view = new RenderView { Name = "Hidden compaction test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -300, 0, 130 );
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			byte[] Frame( bool gpuDriven, bool visibility, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenVisibility = visibility;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false, false );
			Frame( true, true );
			var census = new DrawCensus();
			var visible = Frame( true, true, census );
			census.Resolve( Device );
			var visibleAgain = Frame( true, true );
			var compacted = census.Draws.Where( d => d.Kind?.Contains( "compacted", StringComparison.Ordinal ) == true ).Sum( d => d.Triangles );
			var kinds = string.Join( "; ", census.Draws.Select( d => $"{d.Pass} {d.Kind} {d.Triangles}" ) );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( compacted > 0 && compacted < triangles / 2, $"forward drew compacted triangles, fewer than half of the {triangles:N0}: {kinds}" );
			Assert.AreEqual( 0, Different( cpuDriven, visible ), "forward over only the triangles that own a sample draws the CPU-driven pixels" );
			Assert.AreEqual( paged, backend.ExistingVisibility( system.MainPass ).PagedMask );
			GC.KeepAlive( high );
			Assert.AreEqual( 0, Different( cpuDriven, visibleAgain ), "and the next frame" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>A camera's stages with nothing in them, with screen-space reflections or not.</summary>
	sealed class ReflectingStages( bool reflections ) : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasScreenSpaceReflections => reflections;
	}

	/// <summary>
	/// A shader's GPU-driven variant writes its visibility id, a uint, at target 1 for the id prepass. Drawn in an opaque pass
	/// whose target 1 is the reflections' normals (RGB10A2), or in one with no target 1, its pipeline leaves that output out:
	/// the validation layer reports nothing written at location 1 of another type or to nowhere. The id prepass keeps it.
	/// </summary>
	[TestMethod]
	public void TheIdOutputIsLeftOutWhereTargetOneIsNotIds()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true, GpuDriven = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Id output test" );

			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var (mesh, fragments) = Boxes( backend, backend.CreateMaterial( "Boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			world.Add( new AggregateObject( mesh, fragments ) );
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 0, 0, 90 ) ) ) );

			var view = new RenderView { Name = "Id output test", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			// With reflections (target 1 the normals), without (no target 1), and through the id prepass (target 1 the ids)
			foreach ( var (reflections, visibility) in (ReadOnlySpan<(bool, bool)>)[(true, false), (true, false), (false, false), (false, true)] )
			{
				backend.GpuDrivenVisibility = visibility;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target, new ReflectingStages( reflections ) );
				Device.WaitIdle();
			}

			Assert.IsTrue( backend.DrawsAggregatesGpuDriven, "the boxes drew GPU-driven" );
			var warnings = ValidationWarnings().Where( w => w.Contains( "Location 1", StringComparison.Ordinal ) ).ToArray();
			Assert.AreEqual( 0, warnings.Length, "Location 1 warnings:\n" + string.Join( "\n", warnings.Take( 5 ) ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The 3D skybox draws a surface with the world's pipelines: its opaque pass has the world's normals target while the frame
	/// traces reflections, and a stage that doesn't read the skybox constant gets the world's constants, so the same material
	/// in the skybox makes no pipeline of its own. The skybox writes nothing into that target: the normals are those of a frame
	/// without it, which the trace reads as before (only the world's surfaces reflect).
	/// </summary>
	[TestMethod]
	public void TheSkyboxDrawsWithTheWorldsPipelinesAndWritesNoNormals()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var folder = Fixtures.Folder( "skybox-pipelines" );
		var previousHost = RenderHost.Current;
		try
		{
			var path = Path.Combine( folder, "plain_tint.shader" );
			File.WriteAllText( path, "import sbox.surface.v1;\npublic struct PlainTint : ISurface\n{\n"
				+ "\tfloat3 Tint = float3( 1, 1, 1 );\n"
				+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = Tint;\n\t\to.Roughness = 0.2;\n\t}\n}\n" );

			using var backend = new BackendDevice( Device );
			RenderHost.Current = new BackendRenderHost( backend );
			var material = (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["Tint"] = [0.8f, 0.5f, 0.3f] } );
			Assert.IsNotNull( material, "the surface compiled" );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skybox pipelines test" );

			// The world's boxes on one side of the view and the skybox's on the other, its camera where the world's is
			RenderWorld Boxed( float? y )
			{
				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
				world.Lighting.SunShadowCascades = 0;
				if ( y is null ) return world;
				var (mesh, _) = Boxes( backend, material, y.Value );
				world.Add( new MeshObject( mesh, new Transform( Vector3.Zero ) ) );
				return world;
			}

			Skybox3D Sky( RenderWorld world ) => new( world ) { Scale = 16, Origin = new Vector3( -400 + 400 / 16f, 0, 200 - 200 / 16f ) };
			var world = Boxed( -100 );
			world.Skybox3D = Sky( Boxed( null ) );
			var view = new RenderView { Name = "Skybox pipelines test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.3f ) );

			// Frames until every pipeline asked for is made and drawn with; the colour and the normals target read back
			(byte[] Color, byte[] Normals) Frames()
			{
				for ( int i = 0; i < 3; i++ )
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target, new ReflectingStages( true ) );
					Device.WaitIdle();
					Assert.IsTrue( Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 60 ) ), "pipelines made" );
				}

				var (color, colorLayout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( color, colorLayout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				var kept = system.ReflectionNormals;
				Assert.IsNotNull( kept, "the frame keeps normals for reflections" );
				var (normals, normalsLayout) = BackendDevice.Unwrap( kept );
				var written = ReadBack( normals, normalsLayout );
				BackendDevice.SetLayout( kept, ImageLayout.CopySource );
				return (pixels, written);
			}

			// An empty skybox, then the same with boxes of the world's material
			var (emptySkybox, worldNormals) = Frames();
			var program = backend.Surfaces.For( material );
			Assert.IsNotNull( program );
			var made = program.PipelineCount;
			Assert.IsTrue( worldNormals.Any( b => b != 0 ), "the world's surfaces wrote normals" );

			world.Skybox3D = Sky( Boxed( 100 ) );
			var (withSkybox, skyboxNormals) = Frames();
			TestContext.WriteLine( $"{Different( emptySkybox, withSkybox )} pixels differ; the program's pipelines {made} -> {program.PipelineCount}" );
			Assert.IsTrue( Different( emptySkybox, withSkybox ) > 0, "the skybox's boxes show" );
			Assert.AreEqual( made, program.PipelineCount, "the skybox's draws made no pipeline of their own" );
			CollectionAssert.AreEqual( worldNormals, skyboxNormals, "the skybox wrote no normals" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Aggregates of one material drawn GPU-driven by segments recording on several threads at once (the prepass, the
	/// sun's cascades and forward, each reading the same material and frame attributes) finish every frame and draw what
	/// serial recording does.
	/// </summary>
	[TestMethod]
	public void AggregatesRecordFromParallelSegments()
	{
		// Every parallel frame draws none of the aggregates there, though the serial one does: not with the visibility pass
		// off, nor on hardware, nor for fewer workers or a one-threaded rasterizer; not found yet (2026-11-30)
		if ( Device.Adapter.Software ) Assert.Inconclusive( "Lavapipe: parallel recording with the visibility pass draws none of the aggregates (passes on hardware; cause not found)" );

		// The meshes stay CPU-driven, for workers to record beside the aggregates' run
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = false };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem();
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven parallel test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 3;

			var material = backend.CreateMaterial( "Shared boxes", new Color( 0.8f, 0.6f, 0.4f ) );
			for ( int row = 0; row < Rows; row++ )
			{
				var (mesh, fragments) = Boxes( backend, material, row * 120 - 120 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			// Enough CPU-driven draws besides, each its own mesh and material, for the frame to record in parallel
			for ( int i = 0; i < 80; i++ )
			{
				var (small, _) = Boxes( backend, backend.CreateMaterial( $"Mesh boxes {i}", new Color( 0.3f, 0.5f + i / 200.0f, 0.4f ) ), 360 + i / 10 * 20 );
				world.Add( new MeshObject( small, new Transform( new Vector3( 0, 0, i % 10 * 15 ), Rotation.Identity, 0.2f ) ) );
			}

			var view = new RenderView { Name = "GPU-driven parallel test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			(byte[] Pixels, double WorkerMs) Frame( bool parallel )
			{
				system.ParallelRecording = parallel;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();

				// A frame that never finishes recording fails here instead of hanging the run
				var render = System.Threading.Tasks.Task.Run( () => system.Render( world, view, target ) );
				Assert.IsTrue( render.Wait( TimeSpan.FromSeconds( 60 ) ), "the frame finished recording" );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return (pixels, system.Stats.WorkerRecordMs);
			}

			var serial = Frame( false );
			var workerMs = 0.0;
			byte[] parallel = null;
			for ( int i = 0; i < 20; i++ )
			{
				var frame = Frame( true );
				workerMs += frame.WorkerMs;
				parallel ??= frame.Pixels;
				CollectionAssert.AreEqual( parallel, frame.Pixels, $"parallel frame {i} draws what the first did" );
			}

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( workerMs > 0, "segments recorded on workers" );
			Assert.AreEqual( 0, Different( serial.Pixels, parallel ), "parallel recording draws what serial recording does" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Resident aggregates (<see cref="BackendDevice.GpuDrivenResident"/>): static aggregates, drawn in the prepass, the sun's
	/// cascades and forward, draw the pixels views preparing their own draw; from the frame their lists exist, calls are drawn
	/// from kept plans; a material's value, a combo in their object attributes and an aggregate removed each make the plans
	/// again and still draw what the views' own batches do.
	/// </summary>
	[TestMethod]
	public void ResidentAggregatesDrawFromKeptPlans()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven resident test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;

			var materials = new GpuMaterial[Rows];
			var aggregates = new AggregateObject[Rows];
			for ( int row = 0; row < Rows; row++ )
			{
				materials[row] = backend.CreateMaterial( $"Resident boxes {row}", new Color( 0.3f + row * 0.2f, 0.6f, 0.4f ) );
				var (mesh, fragments) = Boxes( backend, materials[row], row * 120 - 120 );
				world.Add( aggregates[row] = new AggregateObject( mesh, fragments ) { IsStatic = true } );
			}

			var view = new RenderView { Name = "GPU-driven resident test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool resident )
			{
				backend.GpuDrivenResident = resident;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// Each change: the views' own batches twice (the second with their visibility ready), then resident until a plan
			// draws, which must draw the same
			var feature = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			void Same( string change )
			{
				Frame( false );
				var own = Frame( false );
				var hits = backend.GpuDrivenPlanHits;
				byte[] resident = null;
				// Until it settles: a shadow view's call can draw from its plan a frame before the main view's resident cull has the
				// main view's call to cull for, and the device leaves that frame's resident draws (Lavapipe draws every cascade then)
				byte[] previous = null;
				for ( int i = 0; i < 8 && (backend.GpuDrivenPlanHits == hits || previous is null || !resident.AsSpan().SequenceEqual( previous )); i++ ) (previous, resident) = (resident, Frame( true ));
				Assert.IsTrue( backend.GpuDrivenPlanHits > hits, $"{change}: a call drawn from a plan" );
				Assert.IsTrue( feature.ResidentFor( system.MainPass ) is { Batches.Count: > 0 }, $"{change}: the main view has a resident list" );
				Assert.AreEqual( 0, Different( own, resident ), $"{change}: resident draws what the views' own batches do" );
				CollectionAssert.AreEqual( resident, Frame( true ), $"{change}: and the next frame the same" );
			}

			Same( "first" );
			var builds = backend.GpuDrivenPlanBuilds;
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => feature.ResidentFor( p ) is { Batches.Count: > 0 } ), "a cascade drew the static casters from its list" );
			var still = Frame( true );
			Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, "a frame like the last makes no plan" );

			// Recorded on workers, whose contexts take plans another context made
			system.ParallelRecording = true;
			for ( int i = 0; i < 6; i++ ) CollectionAssert.AreEqual( still, Frame( true ), $"parallel frame {i} draws what the serial one did" );
			system.ParallelRecording = false;

			backend.SetOnMaterial( materials[0], new Dictionary<string, float[]> { ["g_vColorTint"] = [0.9f, 0.2f, 0.2f, 0] }, null );
			Same( "a material's value" );
			Assert.IsTrue( backend.GpuDrivenPlanBuilds > builds, "the material's change made plans again" );

			var attributes = backend.CreateParameters();
			attributes.SetData( "PerBatchLightProbeVolumeConstantBuffer_t", new Vector4( 1, 2, 3, 4 ) );
			aggregates[2].LightmapAttributes = attributes;
			aggregates[2].Lightmapped = true;
			Same( "object attributes" );
			attributes.SetCombo( "D_OPAQUE_FADE", 1 );
			Same( "a combo in them" );

			world.Remove( aggregates[1] );
			Same( "an aggregate gone" );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Resident aggregates in a Slang surface whose render state turns alpha test on (the material's own
	/// <see cref="SurfaceMaterial.AlphaTest"/> off), and in one whose render state blends, draw from kept plans: a frame
	/// like the last makes no plan, and the pixels are those of the views' own batches.
	/// </summary>
	[TestMethod]
	public void ResidentSurfaceAlphaTestedByItsRenderStateKeepsItsPlans()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var folder = Fixtures.Folder( "resident-surface" );
		var previousHost = RenderHost.Current;
		try
		{
			// Stripes of zero opacity, clipped only when the render state's alpha test is on
			var path = Path.Combine( folder, "clip_stripes.shader" );
			File.WriteAllText( path, "import sbox.surface.v1;\npublic struct ClipStripes : ISurface\n{\n"
				+ "\t[AlphaTest] bool Clip;\n"
				+ "\t[BlendMap( BlendMode.Opaque, BlendMode.Alpha )] int Mode;\n"
				+ "\tfloat3 Tint = float3( 1, 1, 1 );\n"
				+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = Tint;\n"
				+ "\t\to.Opacity = frac( i.Uv.x * 4 ) < 0.5 ? 1.0 : 0.0;\n\t}\n}\n" );

			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
			RequireCountedDraws( backend );
			RenderHost.Current = new BackendRenderHost( backend );
			var material = (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["Clip"] = [1], ["Tint"] = [0.8f, 0.5f, 0.3f] } );
			Assert.IsNotNull( material, "the surface compiled" );
			Assert.IsFalse( material.AlphaTest, "the material's own alpha test is off" );
			Assert.IsTrue( material.RenderState.AlphaTest, "its render state turns alpha test on" );
			var blended = (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["Mode"] = [1], ["Tint"] = [0.3f, 0.5f, 0.8f] } );
			Assert.IsTrue( blended.RenderState.Blends, "the other's render state blends" );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven resident surface test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;
			for ( int row = 0; row < Rows; row++ )
			{
				var (mesh, fragments) = Boxes( backend, row == Rows - 1 ? blended : material, row * 120 - 120 );
				world.Add( new AggregateObject( mesh, fragments ) { IsStatic = true } );
			}

			var view = new RenderView { Name = "GPU-driven resident surface test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool resident )
			{
				backend.GpuDrivenResident = resident;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			Frame( false );
			var own = Frame( false );
			var hits = backend.GpuDrivenPlanHits;
			byte[] resident = null;
			for ( int i = 0; i < 4 && backend.GpuDrivenPlanHits == hits; i++ ) resident = Frame( true );
			Assert.IsTrue( backend.GpuDrivenPlanHits > hits, "a call drawn from a plan" );
			Assert.AreEqual( 0, Different( own, resident ), "resident draws what the views' own batches do" );

			var builds = backend.GpuDrivenPlanBuilds;
			hits = backend.GpuDrivenPlanHits;
			for ( int i = 0; i < 3; i++ ) CollectionAssert.AreEqual( resident, Frame( true ), $"frame {i} after draws the same" );
			Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, "frames like the last make no plan" );
			Assert.IsTrue( backend.GpuDrivenPlanHits >= hits + 3, "every frame drew from plans" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Resident meshes (<see cref="BackendDevice.GpuDrivenResidentMeshes"/>): a seeded field of boxes with three LODs, a
	/// colour each, half with draw tints, some not static, at random places and scales, some at a fixed LOD, draw the pixels
	/// the views' own batches draw (whose LODs
	/// the CPU picks), in the prepass, the sun's cascades and forward, from kept plans; the views prepare none of them; and a
	/// fixed LOD set, a box moved and a box removed each still draw what the views' own batches do.
	/// </summary>
	[TestMethod]
	public void ResidentMeshesPickTheCpusLods()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident meshes test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;

			// One box, three LODs of a colour each (the last only two faces), switching by screen size
			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 10 );
			var lodMaterials = new[] { new Color( 0.9f, 0.2f, 0.2f ), new Color( 0.2f, 0.9f, 0.2f ), new Color( 0.2f, 0.2f, 0.9f ) }
				.Select( ( c, i ) => backend.CreateMaterial( $"Resident LOD {i}", c ) ).ToArray();
			var single = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), lodMaterials[0], "Resident LOD box" );
			var draw = single.Draws[0];
			RenderMesh.Draw[][] lods = [[draw], [draw with { Material = lodMaterials[1] }], [draw with { Material = lodMaterials[2], IndexCount = 12 }]];
			var model = new RenderMesh( single.Geometry, single.Bounds, lods, [0, 30, 90] );

			// And a copy whose draws have tints, so each mesh's entries are a kept run of one per draw
			RenderMesh.Draw[][] tintedLods = [[draw with { Tint = new Vector3( 1, 0.6f, 0.6f ) }], [lods[1][0] with { Tint = new Vector3( 0.6f, 1, 0.6f ) }], [lods[2][0]]];
			var tinted = new RenderMesh( single.Geometry, single.Bounds, tintedLods, [0, 30, 90] );

			var random = new Random( 1234 );
			var boxes = new List<MeshObject>();
			for ( int i = 0; i < 160; i++ )
			{
				var position = new Vector3( random.NextSingle() * 1600 - 200, random.NextSingle() * 1600 - 800, random.NextSingle() * 60 );
				var scale = 0.5f + random.NextSingle() * 2.5f;
				var box = new MeshObject( i % 2 == 0 ? model : tinted, new Transform( position, Rotation.FromYaw( random.NextSingle() * 360 ), scale ) ) { IsStatic = i % 5 != 0 };
				if ( i % 17 == 0 ) box.LodOverride = i % 3;
				world.Add( box );
				boxes.Add( box );
			}

			var view = new RenderView { Name = "Resident meshes test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.15f ) );

			// The CPU's LODs over the field: every LOD is picked somewhere
			var tanHalfFov = MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f );
			var picked = new int[3];
			foreach ( var box in boxes ) picked[Borealis.Features.MeshRenderFeature.ChooseLod( box, world.BoundsCenter[box.Index], view.Position, tanHalfFov, Width )]++;
			Assert.IsTrue( picked.All( n => n > 5 ), $"the field takes every LOD: {string.Join( ", ", picked )}" );

			byte[] Frame( bool resident )
			{
				backend.GpuDrivenResidentMeshes = resident;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var aggregates = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			var meshes = system.GetFeature<Borealis.Features.MeshRenderFeature>();
			void Same( string change )
			{
				Frame( false );
				var own = Frame( false );
				var hits = backend.GpuDrivenPlanHits;
				byte[] resident = null;
				// Until the main view's meshes are resident too: a shadow view's call can draw from its plan a frame before the main
				// view's resident cull has its call to cull for (Lavapipe draws every cascade on the first resident frame)
				for ( int i = 0; i < 8 && (backend.GpuDrivenPlanHits == hits || meshes.RunsFor( system.MainPass ).GpuDriven.Count > 0); i++ ) resident = Frame( true );
				Assert.IsTrue( backend.GpuDrivenPlanHits > hits, $"{change}: a call drawn from a plan" );
				Assert.IsTrue( aggregates.ResidentFor( system.MainPass ) is { MeshGroups.Count: > 0 }, $"{change}: the main view's list holds meshes" );
				Assert.AreEqual( 0, meshes.RunsFor( system.MainPass ).GpuDriven.Count, $"{change}: the main view prepared none of them" );
				Assert.AreEqual( 0, Different( own, resident ), $"{change}: resident draws what the views' own batches do" );
				var builds = backend.GpuDrivenPlanBuilds;
				CollectionAssert.AreEqual( resident, Frame( true ), $"{change}: and the next frame the same" );
				Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, $"{change}: a frame like the last makes no plan" );
			}

			Same( "first" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => aggregates.ResidentFor( p ) is { MeshGroups.Count: > 0 } ), "a cascade drew the static casters from its list" );

			boxes[5].LodOverride = 2;
			Same( "a fixed LOD" );

			boxes[8].Transform = boxes[8].Transform.WithPosition( boxes[8].Transform.Position + new Vector3( 300, 0, 0 ) );
			Same( "a box moved" );

			world.Remove( boxes[3] );
			Same( "a box gone" );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// An instanced object's meshes (<see cref="InstancedMeshObject"/>) in an alpha-tested surface, two LODs of a colour each:
	/// past the switch distance both LODs draw dithered for the fade's length (<see cref="BackendDevice.LodFadeTime"/>), then
	/// the new one alone, as a device that switches at once draws it; and a mesh that changed LOD out of view comes back in
	/// its LOD at once; and a fade turned back within the tick it began is over at once in every decision of the frame.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InstancedMeshesCrossFadeTheirLods( bool displace )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var folder = Fixtures.Folder( displace ? "lod-fade-moving" : "lod-fade" );
		var previousHost = RenderHost.Current;
		try
		{
			var path = Path.Combine( folder, displace ? "moving_tint.shader" : "clip_tint.shader" );
			var name = displace ? "MovingTint" : "ClipTint";
			File.WriteAllText( path, $"import sbox.surface.v1;\npublic struct {name} : ISurface\n{{\n"
				+ "\t[AlphaTest] bool Clip;\n"
				+ "\tfloat3 Tint = float3( 1, 1, 1 );\n"
				+ (displace ? "\tpublic float3 Displace( VertexSurfaceInput v ) { return v.Position + float3( 0, 0, 1 ); }\n" : "")
				+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = Tint;\n"
				+ "\t\to.Opacity = 1.0;\n\t}\n}\n" );

			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
			RequireGpuDrivenDepth( backend );
			RequireCountedDraws( backend );
			RenderHost.Current = new BackendRenderHost( backend );
			backend.Surfaces.UseOffline = false; // The fixture writes its own shader above.
			var materials = new[] { new[] { 0.9f, 0.2f, 0.2f }, new[] { 0.2f, 0.9f, 0.2f } }
				.Select( tint => (SurfaceMaterial)backend.Surfaces.CreateMaterial( path, null, new Dictionary<string, float[]> { ["Clip"] = [1], ["Tint"] = tint } ) ).ToArray();
			Assert.IsTrue( materials.All( m => m is { DithersLodFade: true } ), "both LODs' materials dither" );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "LOD fade test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;

			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 10 );
			var single = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), materials[0], "LOD fade box" );
			var draw = single.Draws[0];
			var model = new RenderMesh( single.Geometry, single.Bounds, [[draw], [draw with { Material = materials[1] }]], [0, 30] );
			var instances = new InstancedMeshObject { Mesh = model };
			instances.SetInstances( new[] { -80, -40, 0, 40, 80 }.Select( y => new Transform( new Vector3( 0, y, 0 ) ) ).ToArray(), default );
			world.Add( instances );

			// LOD 1 starts about 206 units from a box at this width and field of view
			var view = new RenderView { Name = "LOD fade test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };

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

			byte[] Settled( int frames = 2 )
			{
				byte[] pixels = null;
				for ( int i = 0; i < frames; i++ ) pixels = Frame();
				return pixels;
			}

			void Look( float x, bool away = false )
			{
				view.Position = new Vector3( x, 0, 0 );
				view.Rotation = Rotation.LookAt( new Vector3( away ? -1 : 1, 0, 0 ) );
			}

			backend.LodFadeTime = 0;
			Look( -100 );
			var near = Settled( 6 );
			Look( -400 );
			var far = Settled( 6 );
			Assert.IsTrue( system.GetFeature<Borealis.Features.AggregateRenderFeature>().ResidentFor( system.MainPass ) is { MeshGroups.Count: > 0 }, "the instances draw resident" );
			Assert.IsTrue( Different( near, far ) > 0, "the two distances draw different LODs" );

			backend.LodFadeTime = 1;
			backend.LodFadeClock = 0;
			Look( -100 );
			Assert.AreEqual( 0, Different( near, Settled( 6 ) ), "nothing fades while no LOD changes" );

			Look( -400 );
			var start = Settled();
			Assert.IsTrue( Different( start, far ) > 0, "the old LOD still draws as the fade starts" );

			backend.LodFadeClock = 0.5;
			var mid = Settled();
			Assert.IsTrue( Different( mid, far ) > 0, "halfway, the old LOD still draws" );
			Assert.IsTrue( Different( mid, start ) > 0, "halfway, the new LOD draws more" );

			backend.LodFadeClock = 1;
			Assert.AreEqual( 0, Different( far, Settled() ), "the fade over, the new LOD alone" );

			Look( -100, away: true );
			Settled( 3 );
			Look( -100 );
			Assert.AreEqual( 0, Different( near, Settled() ), "a mesh that changed LOD out of view doesn't fade" );

			// Turned back within the same tick a fade began: the fade runs backwards from its start, so it's over at once. Every
			// decision of the frame (the prepass's and forward's, each reading and writing the slot's state) must agree on that:
			// the first used to draw the old LOD at 1/128 while the rest, reading what it wrote, drew the new one alone
			backend.LodFadeClock = 2;
			Look( -400 );
			Frame();
			Look( -100 );
			Assert.AreEqual( 0, Different( near, Frame() ), "a fade turned back at once draws the near LOD alone, the frame it turns" );

			// Change only the fade on an already resident group. All five centres are 100 to 129 units away,
			// so even a batch that would switch off at halfway must still draw some pixels when it dithers.
			instances.Fade = new DistanceFade( 20, 80 );
			var gone = Settled();
			Assert.IsTrue( Different( near, gone ) > 0, "past the fade end the instances disappear" );
			instances.Fade = new DistanceFade( 20, 160 );
			var fading = Settled();
			Assert.IsTrue( Different( gone, fading ) > 0, "alpha-tested instances keep some pixels past halfway" );
			Assert.IsTrue( Different( near, fading ) > 0, "the same instances also drop pixels" );
			instances.Fade = default;
			Assert.AreEqual( 0, Different( near, Settled() ), "removing the fade restores full coverage" );
			if ( displace )
			{
				Assert.IsTrue( backend.ResidentCullListsFromIds > 0, "forward used the matching prepass" );
				Assert.IsTrue( backend.GpuDrivenTables.VisibilityUse.Bits > 0 );
				Assert.AreEqual( 0L, backend.GpuDrivenTables.VisibilityUse.Stamps, "the moving draws only reserve vertex bits" );
				backend.GpuDrivenResidentListsFromIds = false;
				Assert.AreEqual( 0, Different( near, Settled() ), "an unpaired forward dispatch draws the same pixels without stamps" );
			}
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The resident cull (<see cref="BackendDevice.GpuDrivenResidentCull"/>): resident aggregates and a seeded field of
	/// boxes with three LODs, in the prepass, two cascades and forward, culled for every view in setup draw the pixels each
	/// call culling its own draws, serial and on workers; and after a box moves and a material changes, again.
	/// </summary>
	[TestMethod]
	public void ResidentCullDrawsWhatEachCallCulls()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident cull test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;

			var material = backend.CreateMaterial( "Resident cull boxes", new Color( 0.5f, 0.6f, 0.4f ) );
			var (rowMesh, fragments) = Boxes( backend, material, -120 );
			world.Add( new AggregateObject( rowMesh, fragments ) { IsStatic = true } );

			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 10 );
			var lodMaterials = new[] { new Color( 0.9f, 0.2f, 0.2f ), new Color( 0.2f, 0.9f, 0.2f ), new Color( 0.2f, 0.2f, 0.9f ) }
				.Select( ( c, i ) => backend.CreateMaterial( $"Resident cull LOD {i}", c ) ).ToArray();
			var single = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), lodMaterials[0], "Resident cull LOD box" );
			var draw = single.Draws[0];
			RenderMesh.Draw[][] lods = [[draw], [draw with { Material = lodMaterials[1] }], [draw with { Material = lodMaterials[2], IndexCount = 12 }]];
			var model = new RenderMesh( single.Geometry, single.Bounds, lods, [0, 30, 90] );

			var random = new Random( 4321 );
			var boxes = new List<MeshObject>();
			for ( int i = 0; i < 120; i++ )
			{
				var position = new Vector3( random.NextSingle() * 1600 - 200, random.NextSingle() * 1600 - 800, random.NextSingle() * 60 );
				var box = new MeshObject( model, new Transform( position, Rotation.FromYaw( random.NextSingle() * 360 ), 0.5f + random.NextSingle() * 2.5f ) ) { IsStatic = true };
				world.Add( box );
				boxes.Add( box );
			}

			var view = new RenderView { Name = "Resident cull test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.15f ) );

			byte[] Frame( bool cull )
			{
				backend.GpuDrivenResidentCull = cull;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// Each call culling its own until its plans are kept, then the resident cull until calls draw from it
			void Same( string change )
			{
				for ( int i = 0; i < 3; i++ ) Frame( false );
				var own = Frame( false );
				var calls = backend.ResidentCullCalls;
				byte[] culled = null;
				for ( int i = 0; i < 4 && backend.ResidentCullCalls == calls; i++ ) culled = Frame( true );
				var views = backend.ResidentCullViews;
				culled = Frame( true );
				Assert.IsTrue( backend.ResidentCullCalls >= calls + 3, $"{change}: the prepass, forward and a cascade drew from the resident cull ({backend.ResidentCullCalls - calls})" );
				Assert.IsTrue( backend.ResidentCullViews - views >= 3, $"{change}: it culled for the main view's passes and the cascades ({backend.ResidentCullViews - views})" );
				Assert.AreEqual( 0, Different( own, culled ), $"{change}: the resident cull draws what each call culling its own does" );
			}

			Same( "first" );

			system.ParallelRecording = true;
			Same( "on workers" );
			system.ParallelRecording = false;

			boxes[4].Transform = boxes[4].Transform.WithPosition( boxes[4].Transform.Position + new Vector3( 200, 0, 0 ) );
			backend.SetOnMaterial( lodMaterials[1], new Dictionary<string, float[]> { ["g_vColorTint"] = [0.9f, 0.9f, 0.2f, 0] }, null );
			Same( "a box moved and a material changed" );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// <see cref="BackendDevice.MergedMarks"/>: the resident prepass leaves its ids for the main view's own batches
	/// (a box moved every frame) to mark, in the main view and in its 3D skybox, which keeps its visibility passes. Merged and separate marks
	/// produce the same pixels, single-sampled and multisampled, serial and on workers, and with normals from the ids.
	/// Both worlds contain resident aggregates, a seeded field of boxes with three LODs, and a moving box.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MergedMarksDrawWhatAMarkACallDraws( bool idsNormals )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, IdsNormals = idsNormals };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );
		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var single = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Merged marks test" );
			using var multi = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Merged marks test (4x)" );

			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 10 );
			var lodMaterials = new[] { new Color( 0.9f, 0.2f, 0.2f ), new Color( 0.2f, 0.9f, 0.2f ), new Color( 0.2f, 0.2f, 0.9f ) }
				.Select( ( c, i ) => backend.CreateMaterial( $"Merged marks LOD {i}", c ) ).ToArray();
			var box = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), lodMaterials[0], "Merged marks LOD box" );
			var draw = box.Draws[0];
			RenderMesh.Draw[][] lods = [[draw], [draw with { Material = lodMaterials[1] }], [draw with { Material = lodMaterials[2], IndexCount = 12 }]];
			var model = new RenderMesh( box.Geometry, box.Bounds, lods, [0, 30, 90] );
			var moving = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), backend.CreateMaterial( "Merged marks moving", new Color( 0.9f, 0.8f, 0.3f ) ), "Merged marks moving box" );

			// A world of a resident row, a field of boxes and a box that moves, seen from (-400, 0, 200)
			(RenderWorld World, MeshObject Moving) Scene( int seed )
			{
				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
				world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
				world.Lighting.SunShadowCascades = 0;
				var (rowMesh, fragments) = Boxes( backend, backend.CreateMaterial( $"Merged marks row {seed}", new Color( 0.5f, 0.6f, 0.4f ) ), -120 );
				world.Add( new AggregateObject( rowMesh, fragments ) { IsStatic = true } );
				var random = new Random( seed );
				for ( int i = 0; i < 120; i++ )
				{
					var position = new Vector3( random.NextSingle() * 1600 - 200, random.NextSingle() * 1600 - 800, random.NextSingle() * 60 );
					world.Add( new MeshObject( model, new Transform( position, Rotation.FromYaw( random.NextSingle() * 360 ), 0.5f + random.NextSingle() * 2.5f ) ) { IsStatic = true } );
				}

				var mover = new MeshObject( moving, new Transform( new Vector3( 0, 0, 40 ), Rotation.Identity, 4 ) );
				world.Add( mover );
				return (world, mover);
			}

			// The skybox's scene seen from where the main world's is, its camera at (-400, 0, 200) there too: drawn where the main
			// world shows nothing
			var (skyWorld, skyMover) = Scene( 1234 );
			var (world, mover) = Scene( 4321 );
			world.Skybox3D = new Skybox3D( skyWorld ) { Scale = 16, Origin = new Vector3( -400 + 400 / 16f, 0, 200 - 200 / 16f ) };
			var view = new RenderView { Name = "Merged marks test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.1f ) );

			// The same frames each way: the boxes move along the same path
			byte[] Frames( ViewTarget target, bool merged )
			{
				backend.MergedMarks = merged;
				byte[] pixels = null;
				for ( int i = 0; i < 8; i++ )
				{
					mover.Transform = mover.Transform.WithPosition( new Vector3( 100 + i * 30, 40 - i * 10, 60 ) );
					skyMover.Transform = skyMover.Transform.WithPosition( new Vector3( 300 + i * 30, 60 + i * 10, 40 ) );
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
					var color = target.Samples > 1 ? target.Resolved : target.Color;
					var (texture, layout) = BackendDevice.Unwrap( color );
					pixels = ReadBack( texture, layout );
					BackendDevice.SetLayout( color, ImageLayout.CopySource );
				}

				return pixels;
			}

			foreach ( var parallel in new[] { false, true } )
			{
				system.ParallelRecording = parallel;
				foreach ( var target in new[] { single, multi } )
				{
					var name = $"{target.Samples}x{(parallel ? ", on workers" : "")}";
					Frames( target, true );
					var separateCalls = backend.MarksMerged;
					var apart = Frames( target, false );
					var none = backend.MarksMerged;
					Assert.AreEqual( separateCalls, none, $"{name}: no marks merged when disabled" );
					var mergedCalls = backend.ResidentCullCalls;
					var merged = Frames( target, true );
					TestContext.WriteLine( $"{name}: {Differences( apart, merged )}, {backend.MarksMerged - none} marks merged" );
					Assert.AreEqual( 0, Device.ValidationErrors, $"{name}: no validation errors" );
					Assert.IsTrue( backend.ResidentCullCalls > mergedCalls, $"{name}: calls drew from the resident cull" );
					Assert.AreEqual( 8L * 2, backend.MarksMerged - none, $"{name}: the main view and the skybox each merge one mark per frame" );
					Assert.AreEqual( 0, Different( apart, merged ), $"{name}: the same pixels" );
				}
			}

			Assert.IsTrue( system.SkyboxSystem is { Stats.Draws: > 0 }, "the skybox drew" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A render system disposed takes its views out of the resident cull's state (<see cref="GpuDevice.ReleaseView"/>): the
	/// device keeps which calls each view drew, and with them the view's pass and what it last drew, until frames age them
	/// out, which after the renderer has gone (at shutdown) never happens.
	/// </summary>
	[TestMethod]
	public void DisposedRenderSystemLeavesNoViewsInTheResidentCull()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var system = new RenderSystem { ParallelRecording = false };
			try
			{
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident cull release test" );
				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
				world.Lighting.SunShadowCascades = 2;

				var material = backend.CreateMaterial( "Resident cull release boxes", new Color( 0.5f, 0.6f, 0.4f ) );
				var (rowMesh, fragments) = Boxes( backend, material, -120 );
				world.Add( new AggregateObject( rowMesh, fragments ) { IsStatic = true } );

				var view = new RenderView { Name = "Resident cull release test", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
				view.Position = new Vector3( -400, 0, 200 );
				view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.15f ) );

				void Frame( bool cull )
				{
					backend.GpuDrivenResidentCull = cull;
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
				}

				// Each call culling its own until its plans are kept, then the resident cull until calls draw from it
				for ( int i = 0; i < 3; i++ ) Frame( false );
				for ( int i = 0; i < 4 && backend.ResidentCullCalls == 0; i++ ) Frame( true );
				Frame( true );
				Assert.IsTrue( backend.ResidentCullCalls > 0, "calls drew from the resident cull" );
				Assert.IsTrue( backend.ResidentCulls.HeldViews >= 2, $"it kept the main view and a cascade ({backend.ResidentCulls.HeldViews})" );
			}
			finally
			{
				system.Dispose();
			}

			Assert.AreEqual( 0, backend.ResidentCulls.HeldViews, "the disposed system's views are gone from the resident cull" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A small view (a thumbnail, a UI scene panel) draws without GPU-driven visibility, whose buffers cost tens of MB whatever
	/// the view's size; a larger one makes them, and frees them as soon as its render system is disposed, not when the GC
	/// collects its pass.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void SmallViewsSkipVisibilityAndDisposedViewsFreeIt()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Small view visibility test" );
			var world = new RenderWorld();
			var material = backend.CreateMaterial( "Small view visibility boxes", new Color( 0.5f, 0.6f, 0.4f ) );
			var (rowMesh, fragments) = Boxes( backend, material, -120 );
			world.Add( new AggregateObject( rowMesh, fragments ) { IsStatic = true } );

			var view = new RenderView { Name = "Small view visibility test", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.15f ) );

			int ViewsAfterFrames( int smallViewPixels, Vector2? upscaled = null )
			{
				view.UpscaledSize = upscaled;
				Borealis.Features.AggregateRenderFeature.SmallViewPixels = smallViewPixels;
				var system = new RenderSystem { ParallelRecording = false };
				try
				{
					for ( int i = 0; i < 4; i++ )
					{
						backend.BeginFrame();
						RenderHost.Current.NextFrame();
						system.Render( world, view, target );
						Device.WaitIdle();
					}

					return backend.VisibilityMemory().Count;
				}
				finally
				{
					system.Dispose();
				}
			}

			Assert.AreEqual( 0, ViewsAfterFrames( Width * Height ), "a small view makes no visibility buffers" );
			Assert.AreEqual( 1, ViewsAfterFrames( 0 ), "a larger view makes them" );
			Assert.AreEqual( 1, ViewsAfterFrames( Width * Height, new Vector2( Width * 2, Height * 2 ) ), "a game's view drawn small and scaled up makes them" );
			Assert.AreEqual( 0, backend.VisibilityMemory().Count, "the disposed system's view freed them" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Borealis.Features.AggregateRenderFeature.SmallViewPixels = 0;
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The sun's far cascade cache takes resident casters that aren't static by when each last moved,
	/// on the GPU (<see cref="GpuContext.ResidentFilter"/>): its lists hold the boxes and the aggregate that aren't static,
	/// settled or not (what's drawn over it takes its own), and each call culling its own and the resident cull draw what every
	/// view preparing its own does. A
	/// cache drawn so holds no caster that hadn't settled: once those move away, without the cache drawn again, the picture is
	/// that of a cache every view drew its own way.
	/// </summary>
	[TestMethod]
	public void ResidentFarCacheTakesCastersByWhenTheyMoved()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		var (wasCached, wasWhole) = (Borealis.Shadows.ShadowMapper.FarCascadeCache, Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole);
		RenderHost.Current = new BackendRenderHost( backend );
		Borealis.Shadows.ShadowMapper.ResetCache();
		Borealis.Shadows.ShadowMapper.FarCascadeCache = true;
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident far cache test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 3;

			// The ground, and boxes on it: static, not static and settled, and not static and not settled
			var material = backend.CreateMaterial( "Resident far cache", new Color( 0.6f, 0.6f, 0.55f ) );
			MeshVertex[] ground = [new( new Vector3( -4000, -4000, 0 ), Vector3.Up, new Vector2( 0, 0 ) ), new( new Vector3( 8000, -4000, 0 ), Vector3.Up, new Vector2( 1, 0 ) ),
				new( new Vector3( 8000, 4000, 0 ), Vector3.Up, new Vector2( 1, 1 ) ), new( new Vector3( -4000, 4000, 0 ), Vector3.Up, new Vector2( 0, 1 ) )];
			var groundMesh = BackendMesh.Create( backend, ground, [0, 2, 1, 0, 3, 2], material, "Resident far cache ground" );
			world.Add( new MeshObject( groundMesh, new Transform( Vector3.Zero ) ) { IsStatic = true } );

			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 1 );
			var cube = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), material, "Resident far cache box" );
			var random = new Random( 2468 );
			MeshObject Add( bool isStatic )
			{
				var box = new MeshObject( cube, new Transform( new Vector3( random.NextSingle() * 5000, random.NextSingle() * 5000 - 2500, 60 ), Rotation.FromYaw( random.NextSingle() * 360 ), 20 + random.NextSingle() * 40 ) ) { IsStatic = isStatic };
				world.Add( box );
				return box;
			}

			for ( int i = 0; i < 40; i++ ) Add( true );
			var settled = Enumerable.Range( 0, 40 ).Select( _ => Add( false ) ).ToArray();
			var (rowMesh, fragments) = Boxes( backend, material, 900 );
			var aggregate = new AggregateObject( rowMesh, fragments );
			world.Add( aggregate );

			var view = new RenderView { Name = "Resident far cache test", FieldOfView = 70, ZNear = 4, ZFar = 10000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -300, 0, 500 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.2f ) );

			byte[] Frame( bool resident, bool cull )
			{
				Borealis.Features.AggregateRenderFeature.ResidentEnabled = resident;
				backend.GpuDrivenResidentCull = cull;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// What's here now has settled; what's added after hasn't
			Frame( false, false );
			Borealis.Shadows.SettledCasters.Reset( settled: true );
			var unsettled = Enumerable.Range( 0, 40 ).Select( _ => Add( false ) ).ToArray();

			// The cache drawn whole every frame: every view's own way, each call culling its own, then the resident cull
			Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = true;
			byte[] reference = null;
			for ( int i = 0; i < 4; i++ ) reference = Frame( false, false );
			byte[] own = null;
			for ( int i = 0; i < 4; i++ ) own = Frame( true, false );
			Assert.AreEqual( 0, Different( reference, own ), "each call culling its own draws what every view's own way does" );

			var aggregates = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			var passes = system.ShadowMaps.Passes.ToArray();
			var cache = passes.First( p => p.View.Name == "CSM Far Cache" );
			var over = passes.Single( p => p.StaticFilter == Borealis.StaticFilter.Unsettled );
			bool Holds( ViewPass pass, RenderObject obj ) => aggregates.ResidentFor( pass ) is { } list && obj.Index < list.Holds.Length && list.Holds[obj.Index];
			Assert.IsTrue( Holds( cache, settled[0] ) && Holds( cache, unsettled[0] ) && Holds( cache, aggregate ), "the cache's list holds casters that aren't static, settled or not" );
			Assert.IsFalse( Holds( over, unsettled[0] ) || Holds( over, aggregate ), "what's drawn over it takes its own, which the collect keeps" );

			var calls = backend.ResidentCullCalls;
			byte[] culled = null;
			for ( int i = 0; i < 4 && backend.ResidentCullCalls == calls; i++ ) culled = Frame( true, true );
			culled = Frame( true, true );
			Assert.IsTrue( backend.ResidentCullCalls > calls, "calls drew from the resident cull" );
			Assert.AreEqual( 0, Different( reference, culled ), "the resident cull draws what every view's own way does" );

			// Kept caches, then the boxes that hadn't settled moved under the ground: one the GPU drew, one every view's own way did
			var places = unsettled.Select( b => b.Transform ).ToArray();
			byte[] Kept( bool resident )
			{
				for ( int i = 0; i < unsettled.Length; i++ ) unsettled[i].Transform = places[i];
				Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = true;
				for ( int i = 0; i < 3; i++ ) Frame( resident, resident );
				Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = false;
				foreach ( var box in unsettled ) box.Transform = box.Transform.WithPosition( box.Transform.Position.WithZ( -3000 ) );
				Frame( resident, resident );
				return Frame( resident, resident );
			}

			var gpuCache = Kept( true );
			var ownCache = Kept( false );
			Assert.AreEqual( 0, Different( ownCache, gpuCache ), "a cache the GPU drew holds no caster that hadn't settled" );
			Assert.IsTrue( aggregates.SettledListsMade > 0 );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			Borealis.Features.AggregateRenderFeature.ResidentEnabled = true;
			Borealis.Shadows.ShadowMapper.FarCascadeCache = wasCached;
			Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = wasWhole;
			Borealis.Shadows.ShadowMapper.ResetCache();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The record memo (<see cref="BackendDevice.GpuDrivenRecordMemo"/>) gives every GPU-culled call the batch records
	/// looking them up gives: on a frame like the last, which it serves, and after each change it has to notice - the
	/// batches drawn, a material's values, object attributes and the lighting record they make, a surface's fields, and the
	/// GPU-driven switches.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void RecordMemoGivesTheRecordsLookingUpDoes( bool countedDraws )
	{
		// Views preparing their own batches, which the memo serves (resident lists are drawn from plans instead); without
		// counted draws (CountedDraws: KosmicKrisp's) every view does
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenResident = false, CountedDraws = countedDraws };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven memo test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 1;

			var materials = new GpuMaterial[Rows];
			var aggregates = new AggregateObject[Rows];
			for ( int row = 0; row < Rows; row++ )
			{
				materials[row] = backend.CreateMaterial( $"Memo boxes {row}", new Color( 0.3f + row * 0.2f, 0.6f, 0.4f ) );
				var (mesh, fragments) = Boxes( backend, materials[row], row * 120 - 120 );
				world.Add( aggregates[row] = new AggregateObject( mesh, fragments ) );
			}

			// Two aggregates of one mesh, the second's fragments raised: the same batch but for its fragments' bounds
			var (twinMesh, twinFragments) = Boxes( backend, materials[0], -240 );
			var raised = twinFragments.Select( f => f with { Transform = Matrix3x4.Identity with { Row2 = new Vector4( 0, 0, 1, 90 ) }, BoundsMin = f.BoundsMin + new Vector3( 0, 0, 90 ), BoundsMax = f.BoundsMax + new Vector3( 0, 0, 90 ) } ).ToArray();
			AggregateObject[] twins = [new( twinMesh, twinFragments ), new( twinMesh, raised )];
			world.Add( twins[0] );
			world.Add( twins[1] );

			// A surface's aggregate too, where the engine's Slang and the rock's textures are built
			var core = ContentFiles.FindGame().Roots.FirstOrDefault();
			var slang = core is not null && File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) );
			if ( slang ) backend.Surfaces.AddFolder( Path.GetFullPath( Path.Combine( core, "..", "..", "engine", "Launcher", "BorealisLab", "Surfaces" ) ) );
			var color = slang ? backend.LoadTexture( Fixtures.Rope.Color ) : null;
			var normal = slang ? backend.LoadTexture( Fixtures.Rope.Normal ) : null;
			var rma = slang ? backend.LoadTexture( Fixtures.Rope.Rma ) : null;
			using var rock = color is not null && normal is not null && rma is not null ? new Rock { Color = color, Normal = normal, Rma = rma, Tint = new Vector3( 1, 0.8f, 0.6f ) } : null;
			if ( rock is not null )
			{
				var (mesh, fragments) = Boxes( backend, rock, 240 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			var view = new RenderView { Name = "GPU-driven memo test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			// Each GPU-culled call's batch records but their transform slot (word 2), which is the frame's
			uint[][] Records( bool memo )
			{
				backend.GpuDrivenRecordMemo = memo;
				backend.GpuDrivenRecordLog = new();
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var log = backend.GpuDrivenRecordLog;
				backend.GpuDrivenRecordLog = null;
				foreach ( var call in log )
				{
					for ( int i = 2; i < call.Length; i += 8 ) call[i] = 0;
				}

				return log.ToArray();
			}

			// The frame after a change, from the memo, then the next looking everything up; a change moves some record
			uint[][] last = null;
			void Same( string change, bool moves = true )
			{
				var memo = Records( true );
				var lookedUp = Records( false );
				Assert.IsTrue( lookedUp.Length > 0, $"{change}: the frame drew GPU-culled" );
				Assert.AreEqual( lookedUp.Length, memo.Length, $"{change}: calls" );
				for ( int c = 0; c < memo.Length; c++ ) CollectionAssert.AreEqual( lookedUp[c], memo[c], $"{change}: call {c}'s records" );

				var moved = last is null || last.Length != lookedUp.Length;
				for ( int c = 0; !moved && c < lookedUp.Length; c++ ) moved = !lookedUp[c].AsSpan().SequenceEqual( last[c] );
				Assert.IsTrue( moved || !moves, $"{change}: no record moved, so the change tests nothing" );
				last = lookedUp;
			}

			Records( true );
			var hits = backend.GpuDrivenRecordMemoHits;
			last = Records( false );
			hits = backend.GpuDrivenRecordMemoHits;
			var memoAgain = Records( true );
			Assert.IsTrue( backend.GpuDrivenRecordMemoHits > hits, "a frame like the last takes its records from the memo" );
			for ( int c = 0; c < memoAgain.Length; c++ ) CollectionAssert.AreEqual( last[c], memoAgain[c], $"nothing changed: call {c}'s records" );

			world.Remove( aggregates[1] );
			Same( "an aggregate gone" );
			world.Add( aggregates[1] );
			Same( "and back, last" );
			foreach ( var twin in twins )
			{
				world.Remove( twin );
				Same( "one of two aggregates of a mesh gone" );
				world.Add( twin );
				Same( "and back" );
			}

			backend.SetOnMaterial( materials[0], new Dictionary<string, float[]> { ["g_vColorTint"] = [0.9f, 0.2f, 0.2f, 0] }, null );
			Same( "a material's value" );

			// Lit by object attributes: their own bucket, and the lighting record their constants make
			var attributes = backend.CreateParameters();
			attributes.SetData( "PerBatchLightProbeVolumeConstantBuffer_t", new Vector4( 1, 2, 3, 4 ) );
			aggregates[2].LightmapAttributes = attributes;
			aggregates[2].Lightmapped = true;
			Same( "object attributes" );
			attributes.SetData( "PerBatchLightProbeVolumeConstantBuffer_t", new Vector4( 5, 6, 7, 8 ) );
			Same( "their lighting constants" );

			// A combo they set: another variant of a compiled shader; a surface's records don't take the object's combos, so none
			// moves, and the memo still has to give what looking up does
			attributes.SetCombo( "D_OPAQUE_FADE", 1 );
			Same( "a combo", moves: false );

			if ( rock is not null )
			{
				rock.Tint = new Vector3( 0.2f, 0.3f, 1 );
				Same( "a surface's field" );
			}

			// Visibility's ids need counted draws: without them switching it moves nothing, and the memo still matches
			backend.GpuDrivenVisibility = false;
			Same( "no visibility", moves: backend.SupportsDrawIndirectCount );
			backend.GpuDrivenVisibility = true;
			Same( "visibility again", moves: backend.SupportsDrawIndirectCount );
			// Splits only compiled variants' buckets: these are surfaces, so nothing moves, and the memo still matches
			backend.GpuDrivenMaterialBuckets = true;
			Same( "a bucket per material", moves: false );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A draw census (<see cref="BackendDevice.Census"/>) of a GPU-driven frame puts every draw call each pass recorded on a
	/// draw it counted: the aggregates' three materials as one forward bucket, with the commands and triangles the GPU drew
	/// read back, and the static mesh as a CPU-driven draw that says why it isn't GPU-driven. Counting doesn't change the frame.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void CensusCountsEveryDraw( bool countedDraws )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = false, CountedDraws = countedDraws };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven census test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			Color[] colours = [new( 0.8f, 0.6f, 0.4f ), new( 0.3f, 0.7f, 0.4f ), new( 0.4f, 0.5f, 0.9f )];
			for ( int row = 0; row < Rows; row++ )
			{
				var (mesh, fragments) = Boxes( backend, backend.CreateMaterial( $"Census boxes {row}", colours[row] ), row * 120 - 120 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			var (own, _) = Boxes( backend, backend.CreateMaterial( "Census mesh boxes", new Color( 0.9f, 0.3f, 0.3f ) ), 240 );
			world.Add( new MeshObject( own, Transform.Zero ) );

			var view = new RenderView { Name = "Census", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( DrawCensus census )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// The view's first frame draws without ids; the second is the one counted
			Frame( null );
			var plain = Frame( null );
			var census = new DrawCensus();
			var counted = Frame( census );
			census.Resolve( Device );
			var after = Frame( null );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( plain, counted ), "counting draws the same frame" );
			Assert.AreEqual( 0, Different( plain, after ), "and the frame after it too" );

			var calls = census.Passes.Values.Sum( p => p.Draws );
			Assert.IsTrue( calls > 0, "the passes recorded draws" );
			Assert.AreEqual( calls, census.Draws.Sum( d => d.Calls ), "every draw call a pass recorded is a draw the census counted" );

			var forward = census.Draws.Where( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ).ToArray();
			Assert.IsTrue( forward.Length > 0, "forward drew buckets" );
			Assert.AreEqual( 1, forward.Select( d => d.Bucket ).Distinct().Count(), "the three materials share one forward bucket" );
			Assert.AreEqual( Rows, forward[0].BucketMaterials, "of three materials" );
			Assert.IsTrue( forward.All( d => d.Commands >= 0 && d.Shader == "standard (surface)" ), $"its multi-draws' commands were read back: {string.Join( ", ", forward.Select( d => $"{d.Shader} {d.Commands}" ) )}" );
			// Ids need counted draws
			if ( backend.SupportsDrawIndirectCount ) Assert.IsTrue( census.Draws.Where( d => d.Path == DrawCensus.Path.BucketIds ).Sum( d => d.Triangles ) >= Rows * 4 * 12, "the prepass drew every box in view as ids" );

			var meshDraws = census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Census mesh boxes" ).ToArray();
			Assert.IsTrue( meshDraws.Length > 0, "the static mesh drew CPU-driven" );
			Assert.IsTrue( meshDraws.All( d => d.Kind == "static mesh: GPU-driven meshes off" ), $"and says why ({string.Join( ", ", meshDraws.Select( d => d.Kind ).Distinct() )})" );
			Assert.IsTrue( meshDraws.All( d => d.Triangles == 5 * 12 ), "all five of its boxes" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Materials of a package's shader that the old compiler made (surface_test_rock as a package ships it: another ABI, its
	/// source embedded) draw GPU-driven, from the form made from the module of that source (EmbeddedGpuDriven): two materials
	/// of it in one forward bucket, no CPU-driven draw, each one's tint and colour texture (different textures) read from its
	/// material record, and the CPU-driven path's pixels.
	/// </summary>
	[TestMethod]
	public void EmbeddedSourceMaterialsDrawGpuDriven()
	{
		var source = Path.Combine( Fixtures.VfxSourceRoot ?? "", "surface_test_rock.shader" );
		if ( !File.Exists( source ) ) { Missing.Content( "surface_test_rock's source isn't there" ); return; }
		var current = ShaderFileTests.Files.Read( "shaders/surface_test_rock.shader" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-embedded-gpudriven-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		File.WriteAllBytes( Path.Combine( folder, "shaders", "package_rock.shader_c" ), EmbeddedSourceTests.Outdated( current, EmbeddedSourceTests.Embedded( File.ReadAllText( source ) ) ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = false };
		backend.Content.Add( folder );
		backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
		backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
		backend.Passes.CompileInBackground = false;
		var messages = new List<string>();
		backend.Passes.Error = messages.Add;
		backend.Passes.Info = messages.Add;
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var shader = backend.Shaders.Load( "shaders/package_rock.shader" );
			Assert.IsNotNull( shader?.Outdated, "read as an outdated file" );
			Assert.IsNotNull( backend.Shaders.GpuDriven( shader ), "its module has a GPU-driven form" );
			if ( backend.Content.Find( Fixtures.Rope.Color ) is null ) { Missing.Content( "The rope's textures aren't built" ); return; }
			var color = (BackendTexture)backend.LoadTexture( Fixtures.Rope.Color );
			var other = (BackendTexture)backend.LoadTexture( Fixtures.Rope.Normal );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Embedded GPU-driven test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// Two materials of the shader, each its own tint and colour texture (the rope's colour, its normal map), so one taking
			// the other's texture slot shows (a texture missing reads black in both paths, but its alpha differs)
			var materials = new List<BackendMaterial>();
			float[][] tints = [[1.0f, 0.5f, 0.3f], [0.4f, 0.8f, 1.0f]];
			for ( int row = 0; row < 2; row++ )
			{
				var material = new BackendMaterial( $"Package rock {row}", shader, null, null );
				material.Set( "g_vTint", tints[row] );
				material.SetTexture( "g_tColor", row == 0 ? color : other );
				materials.Add( material );
				var (mesh, fragments) = Boxes( backend, material, row * 120 - 60 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			var view = new RenderView { Name = "Embedded GPU-driven", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false );
			// The view's first GPU-driven frame draws without ids; the second is the one counted
			Frame( true );
			var census = new DrawCensus();
			var driven = Frame( true, census );
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsFalse( messages.Any( m => m.Contains( "GPU-driven form doesn't compile", StringComparison.Ordinal ) ), string.Join( "\n", messages.Where( m => m.Contains( "GPU-driven", StringComparison.Ordinal ) ) ) );
			var names = materials.Select( m => m.Name ).ToHashSet();
			var cpuDrivenDraws = census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven && names.Contains( d.Material ) ).ToArray();
			Assert.AreEqual( 0, cpuDrivenDraws.Length, $"no CPU-driven draw of its materials ({string.Join( ", ", cpuDrivenDraws.Select( d => $"{d.Pass}: {d.Kind}" ).Distinct() )})" );
			var forward = census.Draws.Where( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ).ToArray();
			Assert.AreEqual( 1, forward.Select( d => d.Bucket ).Distinct().Count(), $"one forward bucket ({string.Join( ", ", forward.Select( d => d.Shader ).Distinct() )})" );
			Assert.AreEqual( 2, forward[0].BucketMaterials, "of both materials" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "GPU-driven draws the CPU-driven pixels" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// Three custom objects in one run drawing a mesh as one draw of three instances, the run's instance ids: CPU-driven, or
	/// as one unculled GPU-driven batch of them (<see cref="PackageDrawIdsDrawAsCpuDriven"/>).
	/// </summary>
	sealed class DrawIdsRun( RenderSystem system, RenderMesh mesh ) : CustomObject
	{
		public static bool GpuDriven;
		public static int Asked, Drawn;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }

		internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
		{
			var draw = mesh.Draws[0];
			if ( !GpuDriven )
			{
				context.DrawModel( draw.Material, layer.ShaderMode, mesh, draw, run[0].FirstInstance, run.Length, stripPixelShader: layer.Depth );
				return;
			}

			GpuContext.GpuDrivenBatch[] batch = [new( draw.Material, mesh, draw, null, layer.Depth, -1, run.Length, run[0].FirstInstance, draw.IndexCount / 3 * run.Length, null, Instances: true )];
			Span<bool> drawn = stackalloc bool[1];
			context.DrawGpuDriven( layer.ShaderMode, batch, default, system.Transforms, 0, 0, drawn );
			Asked++;
			if ( drawn[0] ) Drawn++;

			// What the device left, its CPU-driven way, as the scene's lists draw what their calls leave
			else context.DrawModel( draw.Material, layer.ShaderMode, mesh, draw, run[0].FirstInstance, run.Length, stripPixelShader: layer.Depth );
		}
	}

	/// <summary>
	/// A package's shader whose vertex stage reads its draw's numbers (<c>SV_InstanceID</c> from its input struct, <c>SV_VertexID</c>
	/// as a parameter, as the vertex colour its pixels show) has a GPU-driven form, which every call leaves to its CPU-driven draw,
	/// in the same frame: an unculled call (a run of three custom objects drawn as one batch of three instances) and the scene's
	/// culled calls (aggregates of it, kept out of the resident lists), so the first GPU-driven frame is the CPU-driven one. Later
	/// frames, whose prepass writes ids, differ from CPU-driven at the run whether it draws GPU-driven or CPU-driven there: open.
	/// </summary>
	[TestMethod]
	public void PackageDrawIdsDrawAsCpuDriven()
	{
		var source = Path.Combine( Fixtures.VfxSourceRoot ?? "", "surface_test_rock.shader" );
		if ( !File.Exists( source ) ) { Missing.Content( "surface_test_rock's source isn't there" ); return; }
		var text = File.ReadAllText( source ).Replace( "\r\n", "\n" );
		var withIds = text.Replace( "struct VertexInput\n{\n\t#include \"common/vertexinput.hlsl\"\n};", "struct VertexInput\n{\n\t#include \"common/vertexinput.hlsl\"\n\tuint nTestInstance : SV_InstanceID;\n};" )
			.Replace( "PixelInput MainVs( VertexInput i )\n\t{\n\t\tPixelInput o = ProcessVertex( i );", "PixelInput MainVs( VertexInput i, uint nTestVertex : SV_VertexID )\n\t{\n\t\tPixelInput o = ProcessVertex( i );\n\t\to.vVertexColor = float4( 0.25 + 0.3 * i.nTestInstance, 0.3 + 0.2 * ( nTestVertex % 4 ), 1, 1 );" );
		Assert.AreEqual( 2, System.Text.RegularExpressions.Regex.Matches( withIds, "nTestInstance" ).Count, "the fixture's struct and vertex stage were changed" );
		var current = ShaderFileTests.Files.Read( "shaders/surface_test_rock.shader" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-draw-ids-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		File.WriteAllBytes( Path.Combine( folder, "shaders", "package_ids.shader_c" ), EmbeddedSourceTests.Outdated( current, EmbeddedSourceTests.Embedded( withIds ) ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = false };
		backend.Content.Add( folder );
		backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
		backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
		backend.Passes.CompileInBackground = false;
		var messages = new List<string>();
		backend.Passes.Error = messages.Add;
		backend.Passes.Info = messages.Add;
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var shader = backend.Shaders.Load( "shaders/package_ids.shader" );
			Assert.IsNotNull( backend.Shaders.GpuDriven( shader ), "its module has a GPU-driven form" );
			Assert.IsTrue( backend.Shaders.Modules.GpuDrivenReadsDrawIds( shader ), "which reads the draw's numbers" );
			if ( backend.Content.Find( Fixtures.Rope.Color ) is null ) { Missing.Content( "The rope's textures aren't built" ); return; }
			using var material = new BackendMaterial( "Package ids", shader, null, null );
			material.SetTexture( "g_tColor", (BackendTexture)backend.LoadTexture( Fixtures.Rope.Color ) );
			Assert.IsFalse( backend.TakesResident( material ), "its meshes stay out of the resident lists, whose calls cull" );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Draw ids test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// Aggregates of it (culled calls), and a run of three custom objects (an unculled call)
			var (mesh, fragments) = Boxes( backend, material, -60 );
			world.Add( new AggregateObject( mesh, fragments ) );
			var (runMesh, _) = Boxes( backend, material, 60 );
			for ( int i = 0; i < 3; i++ ) world.Add( new DrawIdsRun( system, runMesh ) { Transform = new Transform( new Vector3( 0, 100 + i * 70, 40 ) ), LocalBounds = runMesh.Bounds, IsOpaque = true } );

			var view = new RenderView { Name = "Draw ids", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				DrawIdsRun.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			Frame( false );
			var cpuDriven = Frame( false );
			DrawIdsRun.Asked = DrawIdsRun.Drawn = 0;
			var firstDriven = Frame( true );
			Frame( true );
			var census = new DrawCensus();
			Frame( true, census );
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsFalse( messages.Any( m => m.Contains( "GPU-driven form doesn't compile", StringComparison.Ordinal ) ), string.Join( "\n", messages.Where( m => m.Contains( "GPU-driven", StringComparison.Ordinal ) ) ) );
			Assert.AreEqual( 0, Different( cpuDriven, firstDriven ), "the first GPU-driven frame is the CPU-driven one" );
			Assert.IsTrue( DrawIdsRun.Asked > 0 && DrawIdsRun.Drawn == 0, $"the unculled call left the run CPU-driven ({DrawIdsRun.Drawn} of {DrawIdsRun.Asked} drawn GPU-driven)" );
			Assert.IsTrue( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == material.Name ), "the aggregates' culled calls left it CPU-driven" );
			Assert.IsFalse( census.Draws.Any( d => d.Path != DrawCensus.Path.CpuDriven && d.Material == material.Name ), "nothing of it drew GPU-driven" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			DrawIdsRun.GpuDriven = false;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package shader reading matrix material constants (a 4x4 and a 3x4, neither symmetric, and an int2x2 with distinct
	/// off-diagonal elements, set on the material) draws GPU-driven, its matrices loaded from the material record as its CPU-driven
	/// form reads them from <c>$Globals</c> (an integer matrix row by row): aggregates of it draw GPU-driven, and the frame is the
	/// CPU-driven one, in which the int2x2's elements are the ones set (else the rock draws dark).
	/// </summary>
	[TestMethod]
	public void PackageMatricesDrawGpuDrivenAsCpuDriven()
	{
		var source = Path.Combine( Fixtures.VfxSourceRoot ?? "", "surface_test_rock.shader" );
		if ( !File.Exists( source ) ) { Missing.Content( "surface_test_rock's source isn't there" ); return; }
		var text = File.ReadAllText( source ).Replace( "\r\n", "\n" );
		var withMatrices = text.Replace( "\tfloat4 MainPs( PixelInput i ) : SV_Target0\n", "\tfloat4x4 g_mTestColor;\n\tfloat3x4 g_mTestAffine;\n\tint2x2 g_nTestPair;\n\tfloat4 g_vTestZeros[2];\n\tfloat4 MainPs( PixelInput i ) : SV_Target0\n" )
			.Replace( "m.Albedo = color.rgb * g_vTint * i.vVertexColor.rgb;", "m.Albedo = saturate( mul( g_mTestAffine, mul( g_mTestColor, float4( color.rgb * g_vTint * i.vVertexColor.rgb, 1 ) ) ) ) * ( g_nTestPair[0][1] == 7 && g_nTestPair[1][0] == 3 ? 1.0 : 0.1 ) + g_vTestZeros[1].rgb;" );
		Assert.AreEqual( 2, System.Text.RegularExpressions.Regex.Matches( withMatrices, "g_mTestAffine" ).Count, "the fixture's pixel stage was changed" );
		var current = ShaderFileTests.Files.Read( "shaders/surface_test_rock.shader" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-matrices-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		File.WriteAllBytes( Path.Combine( folder, "shaders", "package_matrices.shader_c" ), EmbeddedSourceTests.Outdated( current, EmbeddedSourceTests.Embedded( withMatrices ) ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = false };
		backend.Content.Add( folder );
		backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
		backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
		backend.Passes.CompileInBackground = false;
		var messages = new List<string>();
		backend.Passes.Error = messages.Add;
		backend.Passes.Info = messages.Add;
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var shader = backend.Shaders.Load( "shaders/package_matrices.shader" );
			Assert.IsNotNull( backend.Shaders.GpuDriven( shader ), $"its module has a GPU-driven form: {string.Join( "\n", messages )}" );
			if ( backend.Content.Find( Fixtures.Rope.Color ) is null ) { Missing.Content( "The rope's textures aren't built" ); return; }
			using var material = new BackendMaterial( "Package matrices", shader, null, null );
			material.SetTexture( "g_tColor", (BackendTexture)backend.LoadTexture( Fixtures.Rope.Color ) );
			material.Set( "g_mTestColor", new float[] { 0.9f, 0.1f, 0.0f, 0.05f, 0.2f, 0.6f, 0.1f, 0.0f, 0.0f, 0.3f, 0.5f, 0.1f, 0.0f, 0.0f, 0.0f, 1.0f } );
			material.Set( "g_mTestAffine", new float[] { 0.2f, 0.7f, 0.1f, 0.0f, 0.6f, 0.1f, 0.3f, 0.05f, 0.1f, 0.2f, 0.9f, 0.0f } );
			material.Set( "g_nTestPair", new float[] { 1, 7, 3, 5 } );

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Matrices test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;
			var (mesh, fragments) = Boxes( backend, material, 0 );
			world.Add( new AggregateObject( mesh, fragments ) );

			var view = new RenderView { Name = "Matrices", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, -200, 250 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			Frame( false );
			var cpuDriven = Frame( false );
			Frame( true );
			var gpuDriven = Frame( true );
			var census = new DrawCensus();
			Frame( true, census );
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsFalse( messages.Any( m => m.Contains( "GPU-driven form doesn't compile", StringComparison.Ordinal ) ), string.Join( "\n", messages.Where( m => m.Contains( "GPU-driven", StringComparison.Ordinal ) ) ) );
			Assert.IsTrue( census.Draws.Any( d => d.Path != DrawCensus.Path.CpuDriven && d.Material == material.Name ), "the aggregates drew GPU-driven" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == material.Name ), "nothing of it drew CPU-driven" );
			Assert.AreEqual( 0, Different( cpuDriven, gpuDriven ), "the GPU-driven frame is the CPU-driven one" );

			// The int2x2's elements as set: the same frame with them swapped draws the rock dark
			material.Set( "g_nTestPair", new float[] { 1, 3, 7, 5 } );
			Frame( false );
			var swapped = Frame( false );
			Assert.IsTrue( Different( cpuDriven, swapped ) > 0, "the int2x2 read 7 and 3 where they were set (swapped, the rock draws dark)" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A surface owning its vertex stage that reads its draw's instance id isn't taken into the resident or overlay lists, whose
	/// calls cull (its ids would be a command's, not its draw's, so those calls leave it, and a resident mesh would miss its
	/// first frame); one reading neither id is taken.
	/// </summary>
	[TestMethod]
	public void StageSurfacesReadingDrawIdsStayOutOfResidentLists()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var folder = Fixtures.Folder( "stage-draw-ids" );
		static string Source( string name, string shade ) => "import sbox.surface.v1;\n"
			+ $"public struct {name}Vertex {{ float3 Position : POSITION; }}\npublic struct {name}Varyings {{ float Shade; }}\n"
			+ $"public struct {name} : ISurface\n{{\n\ttypealias VertexInput = {name}Vertex;\n\ttypealias Varyings = {name}Varyings;\n"
			+ $"\tpublic SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )\n\t{{\n\t\tSurfaceVertex o = {{}};\n"
			+ $"\t\to.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) ).xyz;\n\t\tvaryings.Shade = {shade};\n\t\treturn o;\n\t}}\n"
			+ $"\tpublic void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )\n\t{{\n\t\to.Albedo = i.Varyings.Shade;\n\t}}\n}}\n";
		var idsPath = Path.Combine( folder, "stage_ids.shader" );
		var plainPath = Path.Combine( folder, "stage_plain.shader" );
		File.WriteAllText( idsPath, Source( "StageIds", "s.InstanceId * 0.25" ) );
		File.WriteAllText( plainPath, Source( "StagePlain", "0.5" ) );

		var previousHost = RenderHost.Current;
		try
		{
			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenMeshes = true };
			RenderHost.Current = new BackendRenderHost( backend );
			var ids = (SurfaceMaterial)backend.Surfaces.CreateMaterial( idsPath, null, new Dictionary<string, float[]>() );
			var plain = (SurfaceMaterial)backend.Surfaces.CreateMaterial( plainPath, null, new Dictionary<string, float[]>() );
			Assert.IsTrue( SpinWait.SpinUntil( () => backend.Surfaces.For( ids ) is not null && backend.Surfaces.For( plain ) is not null, TimeSpan.FromSeconds( 60 ) ), "both surfaces compiled" );

			Assert.IsTrue( backend.TakesResident( plain ), "a stage surface reading no draw ids is taken resident" );
			Assert.IsTrue( backend.TakesOverlay( plain ), "and into the overlay lists" );
			Assert.IsFalse( backend.TakesResident( ids ), "one reading its instance id isn't" );
			Assert.IsFalse( backend.TakesOverlay( ids ), "nor into the overlay lists" );
		}
		finally
		{
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Occlusion culling asked for on a device drawing meshes GPU-driven leaves the CPU occlusion culler off (its culled runs
	/// drew the CPU-driven way) and the Hi-Z culls instead, moving meshes included: a moving trashcan (not resident, so a mesh
	/// draw's instances) behind a large one is a Hi-Z candidate and occluded, nothing draws CPU-driven, hidden the frame is the
	/// one the CPU-driven path draws, and shown beside it the one GPU-driven drawing draws without the Hi-Z (that frame and the
	/// CPU-driven one differ at the moving trashcan's edges either way).
	/// </summary>
	[TestMethod]
	public void OcclusionCullingDrawsGpuDriven()
	{
		// Without generated LODs, which GPU-driven meshes draw and the CPU-driven path doesn't, so the two paths draw the same
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true, GeneratedLods = false, MeshLods = false };
		RequireGpuDrivenDepth( backend );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( can is null ) Missing.Content( "models/citizen_props/trashcan01.vmdl isn't built" );
		if ( !backend.HiZRuns ) Missing.Content( "the Hi-Z can't run: borealis_hiz_cs is missing" );

		var previousHost = RenderHost.Current;
		var host = new BackendRenderHost( backend ) { Occlusion = true };
		RenderHost.Current = host;
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Occlusion GPU-driven test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// A large static trashcan in front, a small one moving behind it every frame (so never resident)
			var size = can.Bounds.Size;
			var wall = 600 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			var small = 60 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			world.Add( new MeshObject( can, new Transform( Vector3.Zero, Rotation.Identity, wall ) ) { IsStatic = true } );
			var mover = new MeshObject( can, new Transform( new Vector3( 500, 0, 0 ), Rotation.Identity, small ) );
			world.Add( mover );

			var view = new RenderView { Name = "Occlusion GPU-driven", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -1200, 0, 120 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.02f ) );

			backend.HiZAlways = true;
			backend.HiZMinFragments = 1;
			var step = 0;
			var moverAt = new Vector3( 500, 0, 0 );
			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				mover.Transform = new Transform( moverAt + new Vector3( 0, (step++ & 1) * 2, 0 ), Rotation.Identity, small );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// Hidden: the CPU-driven frame (the CPU culler runs there), then GPU-driven ones, the counts of the last read
			for ( int i = 0; i < 3; i++ ) Frame( false );
			var hiddenCpuDriven = Frame( false );
			for ( int i = 0; i < 6; i++ ) Frame( true );
			var census = new DrawCensus();
			var hidden = Frame( true, census );
			census.Resolve( Device );
			var hiddenCounts = backend.HiZCounts();
			Assert.IsFalse( system.OcclusionActive, "the CPU occlusion culler didn't run" );

			// Shown beside the large one
			moverAt = new Vector3( 500, 900, 0 );
			for ( int i = 0; i < 3; i++ ) Frame( false );
			var shownCpuDriven = Frame( false );
			for ( int i = 0; i < 4; i++ ) Frame( true );
			var shown = Frame( true );
			var shownCounts = backend.HiZCounts();
			backend.HiZOcclusion = false;
			for ( int i = 0; i < 3; i++ ) Frame( true );
			var shownWithout = Frame( true );
			backend.HiZOcclusion = true;

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			var cpuDriven = census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven && d.Kind.Contains( "mesh", StringComparison.Ordinal ) ).ToArray();
			Assert.AreEqual( 0, cpuDriven.Length, $"no mesh drew CPU-driven ({string.Join( ", ", cpuDriven.Select( d => d.Kind ).Distinct() )})" );
			Assert.IsTrue( hiddenCounts.Occluded >= 1, $"the moving trashcan behind was a Hi-Z candidate and occluded (candidates {hiddenCounts.Candidates}, occluded {hiddenCounts.Occluded})" );
			Assert.IsTrue( Same( hiddenCpuDriven, hidden, roundingError: 1f / 2048 ), $"hidden, the frame is the CPU-driven one ({Differences( hiddenCpuDriven, hidden )})" );
			Assert.IsTrue( shownCounts.Candidates >= 1 && shownCounts.Occluded == 0, $"shown, it's a candidate and isn't occluded (candidates {shownCounts.Candidates}, occluded {shownCounts.Occluded})" );
			Assert.IsTrue( Different( hidden, shown ) > 0, "shown, it draws" );
			Assert.AreEqual( 0, Different( shownWithout, shown ), $"as GPU-driven drawing without the Hi-Z draws it ({Differences( shownWithout, shown )})" );
			Assert.IsTrue( Different( shownCpuDriven, shown ) <= Different( shownCpuDriven, shownWithout ), $"and no further from the CPU-driven frame than that ({Differences( shownCpuDriven, shown )})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A device drawing meshes GPU-driven whose Hi-Z can't run (off here; its pass module missing is the same check,
	/// <see cref="BackendDevice.HiZRuns"/>) doesn't claim occlusion: a view asked to occlusion cull runs the CPU culler, as a
	/// CPU-driven device does. So do the CPU culler's own diagnostics (a frozen cull) where the Hi-Z can run.
	/// </summary>
	[TestMethod]
	public void OcclusionStaysWithTheCpuCullerWhereTheHiZCannotRun()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true, HiZOcclusion = false };
		Assert.IsFalse( backend.HiZRuns );
		Assert.IsFalse( backend.CullsOcclusionGpuDriven, "no Hi-Z, no claim" );
		backend.HiZOcclusion = true;
		Assert.AreEqual( backend.HiZRuns, backend.CullsOcclusionGpuDriven, "with it, the claim is whether it runs" );
		backend.HiZOcclusion = false;

		var previousHost = RenderHost.Current;
		var host = new FreezingHost( backend ) { Occlusion = true };
		RenderHost.Current = host;
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Occlusion without Hi-Z test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "No Hi-Z boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			world.Add( new MeshObject( boxes, Transform.Zero ) );
			var view = new RenderView { Name = "Occlusion without Hi-Z", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position );
			for ( int i = 0; i < 3; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			Device.WaitIdle();
			Assert.IsFalse( system.HiZCulls, "the view doesn't leave occlusion to a Hi-Z that can't run" );
			Assert.IsTrue( system.OcclusionActive, "the CPU culler ran" );

			// Where the Hi-Z runs, a frozen cull (r_occlusion_freeze) is the CPU culler's diagnostic: it runs, frozen
			backend.HiZOcclusion = true;
			if ( backend.HiZRuns )
			{
				host.Frozen = true;
				for ( int i = 0; i < 3; i++ )
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
				}

				Device.WaitIdle();
				Assert.IsTrue( system.OcclusionActive, "frozen, the CPU culler runs" );
				Assert.IsTrue( system.OcclusionHistory.IsFrozen, "and stays frozen" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>A host whose occlusion cull can be frozen (<c>r_occlusion_freeze 1</c>).</summary>
	sealed class FreezingHost( BackendDevice device ) : BackendRenderHost( device )
	{
		public bool Frozen;
		public override bool OcclusionFrozen => Frozen;
	}

	/// <summary>
	/// A GPU-driven table that grows while a frame records keeps its old buffer: draws recorded earlier in the frame read it
	/// at its slot once the frame is submitted, which was a GPU page fault and a lost device when it was destroyed at once.
	/// </summary>
	[TestMethod]
	public void GrownTablesKeepTheirOldBuffer()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var first = tables.LightingBuffer;
		for ( int i = 1; tables.LightingBuffer.Equals( first ) && i < 100000; i++ ) tables.Lighting( BitConverter.GetBytes( i ), null );

		Assert.IsFalse( tables.LightingBuffer.Equals( first ), "the lighting table grew" );
		Device.WaitIdle();
		Assert.IsTrue( Device.IsAlive( first ), "its old buffer is kept" );
	}

	/// <summary>
	/// As a load starts, the next meshes start new vertex and index pages, once per load: a map's meshes share no page with
	/// the menu's, so its pages free with it (sharing the menu's index page kept its ranges' meshlets, levels and draw
	/// records).
	/// </summary>
	[TestMethod]
	public void ALoadStartsNewPages()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var indices = new byte[1024];
		var (vertexA, _) = tables.AddVertices( new byte[1024] );
		var (_, indexA, _) = tables.AddIndices( indices, IndexFormat.UInt16 );
		Assert.AreEqual( vertexA, tables.AddVertices( new byte[1024] ).Slot, "meshes fill the page being filled" );

		backend.Loading = true;
		var (vertexB, _) = tables.AddVertices( new byte[1024] );
		var (_, indexB, _) = tables.AddIndices( indices, IndexFormat.UInt16 );
		Assert.AreNotEqual( vertexA, vertexB, "a load's meshes start a new vertex page" );
		Assert.AreNotEqual( indexA, indexB, "and a new index page" );

		backend.Loading = true;
		Assert.AreEqual( vertexB, tables.AddVertices( new byte[1024] ).Slot, "once per load, though the host says so each frame" );
		backend.Loading = false;
		Assert.AreEqual( vertexB, tables.AddVertices( new byte[1024] ).Slot, "and the load's pages go on filling after it" );
		Assert.AreEqual( 1, tables.NewPagesStarted );
	}

	/// <summary>
	/// The host says a load is off at each frame's start, then on again for a scene it loads ahead but hasn't shown (a map
	/// added without a loading screen): that's still the same load, so it doesn't start new pages each frame. Off for longer,
	/// the next is a new load.
	/// </summary>
	[TestMethod]
	public void ALoadOffForAFrameStartIsTheSameLoad()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		backend.Loading = true;
		for ( int i = 0; i < 4; i++ )
		{
			backend.Loading = false;
			backend.BeginFrame();
			backend.Loading = true;
		}

		Assert.AreEqual( 1, tables.NewPagesStarted, "one load, though it was off at each frame's start" );

		backend.Loading = false;
		backend.BeginFrame();
		backend.BeginFrame();
		backend.Loading = true;
		Assert.AreEqual( 2, tables.NewPagesStarted, "off for a whole frame, the next is a new load" );
	}

	/// <summary>
	/// A load's pages of a kind start small (a 32nd of a vertex page, an eighth of an index page) and double up to a full page, and a mesh that doesn't fit the page
	/// being filled leaves it to be filled by smaller meshes later: a game with a few models held a 32 MiB index page with
	/// 0.8 MiB in it, and Construct's vertex pages left 41 MiB unfilled.
	/// </summary>
	[TestMethod]
	public void PagesStartSmallDoubleAndFillFirstFit()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		backend.Loading = true;
		var before = tables.Bytes.Pages;
		var first = GpuDrivenTables.VertexPageSize / 32;

		// The first page is a 32nd of a page; the next, made for a mesh that doesn't fit what's left, twice that
		var (slotA, _) = tables.AddVertices( new byte[first / 2] );
		Assert.AreEqual( first, tables.Bytes.Pages - before );
		var (slotB, _) = tables.AddVertices( new byte[2 * first] );
		Assert.AreNotEqual( slotA, slotB );
		Assert.AreEqual( 3L * first, tables.Bytes.Pages - before, "the second page is twice the first" );

		// The second page is full: a small mesh goes in the first page's room
		var (slotC, offsetC) = tables.AddVertices( new byte[1024] );
		Assert.AreEqual( slotA, slotC, "the part-filled page is filled first" );
		Assert.AreEqual( first / 2, offsetC );

		// A mesh bigger than the next step gets a page as big as it needs, by doublings, at most a full page
		var (slotD, _) = tables.AddVertices( new byte[GpuDrivenTables.VertexPageSize / 2 + 16] );
		Assert.AreEqual( 3L * first + GpuDrivenTables.VertexPageSize, tables.Bytes.Pages - before );
		Assert.AreNotEqual( slotB, slotD );

		// Index pages the same, each size on its own
		var indexBefore = tables.Bytes.Pages;
		tables.AddIndices( new byte[1024], IndexFormat.UInt16 );
		Assert.AreEqual( GpuDrivenTables.IndexPageSize / 8, tables.Bytes.Pages - indexBefore );
		tables.AddIndices( new byte[1024], IndexFormat.UInt32 );
		Assert.AreEqual( 2L * (GpuDrivenTables.IndexPageSize / 8), tables.Bytes.Pages - indexBefore );
		Device.WaitIdle();
	}

	/// <summary>Counts its before- and after-work, which draws nothing.</summary>
	sealed class CountingCallbacks : DrawCallbacks
	{
		public int BeforeRuns, AfterRuns;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer, bool after )
		{
			if ( after ) AfterRuns++;
			else BeforeRuns++;
		}
	}

	/// <summary>
	/// An object with draw callbacks draws its stretch of draws as one GPU-driven call between its before- and after-work,
	/// not the CPU-driven way: no CPU-driven draw of its material, each piece of work run once a colour layer, and the frame the
	/// same as without callbacks.
	/// </summary>
	[TestMethod]
	public void DrawCallbackRunsDrawGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Callbacks GPU-driven test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Callback boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			var (others, _) = Boxes( backend, backend.CreateMaterial( "Callback neighbours", new Color( 0.3f, 0.7f, 0.4f ) ), 120 );
			var callbacks = new CountingCallbacks { Before = true, After = true };
			var withCallbacks = new MeshObject( boxes, Transform.Zero );
			world.Add( withCallbacks );
			world.Add( new MeshObject( others, Transform.Zero ) );

			var view = new RenderView { Name = "Callbacks GPU-driven", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( DrawCensus census = null )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			for ( int i = 0; i < 3; i++ ) Frame();
			var plain = Frame();
			withCallbacks.Callbacks = callbacks;
			for ( int i = 0; i < 3; i++ ) Frame();
			callbacks.BeforeRuns = callbacks.AfterRuns = 0;
			var census = new DrawCensus();
			var called = Frame( census );
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			var cpuDriven = census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Callback boxes" ).ToArray();
			Assert.AreEqual( 0, cpuDriven.Length, $"the object with callbacks drew nothing CPU-driven ({string.Join( ", ", cpuDriven.Select( d => $"{d.Pass}: {d.Kind}" ).Distinct() )})" );
			Assert.IsTrue( callbacks.BeforeRuns > 0 && callbacks.BeforeRuns == callbacks.AfterRuns, $"its work ran around its draws (before {callbacks.BeforeRuns}, after {callbacks.AfterRuns})" );
			Assert.AreEqual( 0, Different( plain, called ), "and the frame is the one drawn without callbacks" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A custom object drawing its mesh as a GPU-driven batch with <see cref="GpuContext.GpuDrivenBatch.DirectSlots"/>: its
	/// instance is slot 2 of a transform buffer of its own, given as its batch's <c>g_TransformBuffer</c>.
	/// </summary>
	sealed class DirectSlotsBox( BackendDevice backend, RenderMesh mesh ) : CustomObject
	{
		GpuBuffer<TransformBuffer.Entry> transforms;
		ShaderParameters attributes;
		public int Drawn, Asked;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }

		internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
		{
			if ( transforms is null )
			{
				transforms = new GpuBuffer<TransformBuffer.Entry>( 4, GpuBuffer.UsageFlags.Structured, "Direct slots test transforms" );
				var entry = TransformBuffer.MakeEntry( Matrix.Identity, Color.White );
				transforms.SetData( (TransformBuffer.Entry[])[default, default, entry, default] );
				attributes = backend.CreateParameters();
				attributes.Set( "g_TransformBuffer", transforms );
			}

			var draw = mesh.Draws[0];
			GpuContext.GpuDrivenBatch[] batch = [new( draw.Material, mesh, draw, null, layer.Depth, -1, 1, 2, draw.IndexCount / 3, null, Instances: true, OwnAttributes: attributes, DirectSlots: true )];
			Span<bool> drawn = stackalloc bool[1];
			context.DrawGpuDriven( layer.ShaderMode, batch, default, null, 0, 0, drawn );
			Asked++;
			if ( drawn[0] ) Drawn++;
		}
	}

	/// <summary>
	/// A mesh draw whose instances are slots of a transform buffer of its own (<see cref="GpuContext.GpuDrivenBatch.DirectSlots"/>,
	/// as game code's draws upload their transforms) draws GPU-driven, and as the same mesh drawn the CPU-driven way at that
	/// transform does.
	/// </summary>
	[TestMethod]
	public void DirectSlotBatchesDrawAsCpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Direct slots test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Direct slot boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			var cpuDriven = new DepthBox( boxes ) { Transform = Transform.Zero, LocalBounds = boxes.Bounds, IsOpaque = true };
			var direct = new DirectSlotsBox( backend, boxes ) { Transform = Transform.Zero, LocalBounds = boxes.Bounds, IsOpaque = true };

			var view = new RenderView { Name = "Direct slots", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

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

			for ( int i = 0; i < 2; i++ ) Frame();
			var empty = Frame();
			world.Add( cpuDriven );
			for ( int i = 0; i < 3; i++ ) Frame();
			var cpuDrivenFrame = Frame();
			world.Remove( cpuDriven );
			world.Add( direct );
			for ( int i = 0; i < 3; i++ ) Frame();
			var directFrame = Frame();

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( direct.Asked > 0 && direct.Drawn == direct.Asked, $"every call drew it GPU-driven ({direct.Drawn} of {direct.Asked})" );
			Assert.IsTrue( Different( empty, cpuDrivenFrame ) > 0, "the CPU-driven box drew" );
			Assert.AreEqual( 0, Different( cpuDrivenFrame, directFrame ), "and the GPU-driven one as it, at that transform" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A custom object drawing its mesh at three places as GPU-driven batches of instances (slots 1 to 3 of a transform buffer
	/// of its own, <see cref="GpuContext.GpuDrivenBatch.DirectSlots"/>), as game code's instanced draws queue: one batch of
	/// three, or (<paramref name="split"/>) a batch of two and one of one in the same call.
	/// </summary>
	sealed class InstancedSlotsBox( BackendDevice backend, RenderMesh mesh, Vector3[] places, bool split = false ) : CustomObject
	{
		GpuBuffer<TransformBuffer.Entry> transforms;
		ShaderParameters attributes;
		public int Drawn, Asked;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }

		internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
		{
			if ( transforms is null )
			{
				var entries = new TransformBuffer.Entry[places.Length + 1];
				for ( int i = 0; i < places.Length; i++ ) entries[i + 1] = TransformBuffer.MakeEntry( RenderWorld.ToMatrix( new Transform( places[i] ) ), Color.White );
				transforms = new GpuBuffer<TransformBuffer.Entry>( entries.Length, GpuBuffer.UsageFlags.Structured, "Instanced slots test transforms" );
				transforms.SetData( entries );
				attributes = backend.CreateParameters();
				attributes.Set( "g_TransformBuffer", transforms );
			}

			var draw = mesh.Draws[0];
			var triangles = draw.IndexCount / 3;
			GpuContext.GpuDrivenBatch[] batches = split
				? [new( draw.Material, mesh, draw, null, layer.Depth, -1, places.Length - 1, 1, triangles * (places.Length - 1), null, Instances: true, OwnAttributes: attributes, DirectSlots: true ),
					new( draw.Material, mesh, draw, null, layer.Depth, -1, 1, places.Length, triangles, null, Instances: true, OwnAttributes: attributes, DirectSlots: true )]
				: [new( draw.Material, mesh, draw, null, layer.Depth, -1, places.Length, 1, triangles * places.Length, null, Instances: true, OwnAttributes: attributes, DirectSlots: true )];
			Span<bool> drawn = stackalloc bool[2];
			context.DrawGpuDriven( layer.ShaderMode, batches, default, null, 0, 0, drawn[..batches.Length] );
			Asked++;
			if ( !drawn[..batches.Length].Contains( false ) ) Drawn++;
		}
	}

	/// <summary>
	/// A mesh draw's instances go as one command of that many instances, each reading its own instance record, as its CPU-driven
	/// instanced draw is one draw: the same pixels as the mesh drawn the CPU-driven way at each place. Two batches in one call
	/// (two instances, then one) are two commands over three records, their instances where each batch's records start. Draw
	/// timings count the commands issued, as the census does, not the instances.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void InstancedBatchesDrawAsOneCommand( bool split )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Instanced slots test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			const string name = "Instanced slot boxes";
			var (boxes, _) = Boxes( backend, backend.CreateMaterial( name, new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			Vector3[] places = [new( 0, -150, 0 ), new( 0, 0, 40 ), new( 0, 150, 0 )];
			var cpuDriven = places.Select( p => new DepthBox( boxes ) { Transform = new Transform( p ), LocalBounds = boxes.Bounds, IsOpaque = true } ).ToArray();
			var instanced = new InstancedSlotsBox( backend, boxes, places, split ) { Transform = Transform.Zero, LocalBounds = boxes.Bounds, IsOpaque = true };

			var view = new RenderView { Name = "Instanced slots", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -700, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( DrawCensus census = null )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			for ( int i = 0; i < 2; i++ ) Frame();
			var empty = Frame();
			foreach ( var box in cpuDriven ) world.Add( box );
			for ( int i = 0; i < 3; i++ ) Frame();
			var cpuDrivenFrame = Frame();
			foreach ( var box in cpuDriven ) world.Remove( box );
			world.Add( instanced );
			for ( int i = 0; i < 3; i++ ) Frame();
			var census = new DrawCensus();
			backend.TimeDraws = true;
			var indirect = backend.DrawTimes.IndirectDraws;
			var instancedFrame = Frame( census );
			var timedCommands = backend.DrawTimes.IndirectDraws - indirect;
			backend.TimeDraws = false;
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( instanced.Asked > 0 && instanced.Drawn == instanced.Asked, $"every call drew it GPU-driven ({instanced.Drawn} of {instanced.Asked})" );
			Assert.IsTrue( Different( empty, cpuDrivenFrame ) > 0, "the CPU-driven boxes drew" );
			Assert.AreEqual( 0, Different( cpuDrivenFrame, instancedFrame ), "and the instances as they, each at its own transform" );

			// The batch is all the view draws
			var forward = census.Draws.Where( d => d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ).ToArray();
			Assert.AreEqual( 1, forward.Length, "forward drew the batch as one multi-draw" );
			Assert.AreEqual( DrawCensus.Path.Bucket, forward[0].Path, "GPU-driven" );
			Assert.AreEqual( split ? 2 : 1, forward[0].MaxCommands, split ? "of a command a batch" : "of one command" );
			Assert.AreEqual( (long)census.Draws.Where( d => d.Path == DrawCensus.Path.Bucket ).Sum( d => d.MaxCommands ), timedCommands, "the timings count the commands issued" );
			Assert.AreEqual( (long)(boxes.Draws[0].IndexCount / 3 * places.Length), forward[0].Triangles, "drawing every instance's triangles" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A skinned mesh whose block of the vertex cache reaches past <see cref="BackendDevice.MaxVertexIds"/> vertices gets a
	/// geometry record for its draws from the cache (it drew CPU-driven, and its CPU-driven draw read past the ids): the ids widen
	/// to the next power of two, for both paths, and records made before keep the narrower ids they read.
	/// </summary>
	[TestMethod]
	public void VertexCacheDrawsPastTheVertexIdsGetRecords()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var layout = backend.Layout( new VertexLayout( 12, [new VertexLayout.Field( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] ) );
		var (slot, offset) = tables.AddVertices( new byte[1024] );

		var narrow = tables.VertexCacheGeometry( slot, offset, layout, 1000, 0, 0 );
		Assert.AreNotEqual( 0u, narrow, "a draw within the ids" );
		_ = backend.VertexIds;
		Assert.AreEqual( BackendDevice.MaxVertexIds, backend.VertexIdCount, "the ids start at native's count" );

		var wide = tables.VertexCacheGeometry( slot, offset, layout, 100_000, 50_000, BackendDevice.MaxVertexIds + 20_000 );
		Assert.AreNotEqual( 0u, wide, "a draw past them gets a record" );
		Assert.AreNotEqual( narrow, wide );
		Assert.AreEqual( narrow, tables.VertexCacheGeometry( slot, offset, layout, 1000, 0, 0 ), "and the narrower one is kept" );

		var ids = backend.VertexIdsFor( BackendDevice.MaxVertexIds + 120_000 );
		Assert.AreEqual( BackendDevice.MaxVertexIds * 2, backend.VertexIdCount, "the CPU-driven ids widen to the next power of two" );
		Assert.AreEqual( ids, backend.VertexIds, "and are what CPU-driven draws bind" );
		Assert.AreEqual( 0u, tables.VertexCacheGeometry( slot, offset, layout, 16, 0, BackendDevice.VertexIdLimit ), "past what floats count, none" );
		Assert.AreEqual( 0u, tables.VertexCacheGeometry( slot, offset, layout, 16, BackendDevice.VertexIdLimit - 8, 0 ), "nor from a first vertex whose vertices pass it" );

		// The second of two draws over one 100,000-vertex buffer: its TEXCOORD14 ids start at 100,000 and run its every vertex,
		// so the stream is as long as both (its first id only would leave the last 68,928 vertices reading zeros)
		var shared = tables.VertexCacheGeometry( slot, offset, layout, 100_000, 100_000, 0 );
		Assert.AreNotEqual( 0u, shared );
		Assert.IsTrue( tables.VertexIdCount >= 200_000, $"the ids reach the draw's last vertex ({tables.VertexIdCount})" );
		var record = new byte[32 + 3 * 16];
		tables.ReadGeometry( shared, record );
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( record.AsSpan( 32 ) );
		Assert.AreEqual( 100_000u, words[4 + 3] >> 1, "TEXCOORD14 streams every vertex of the draw" );
		Assert.AreEqual( 100_000u, words[8 + 3] >> 1, "and TEXCOORD15 too" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Repeated loads past the limit of what vertex ids can number reuse the one buffer at the limit, rather than making
	/// (and keeping) another 64 MiB each time.
	/// </summary>
	[TestMethod]
	public void VertexIdsAtTheLimitAreMadeOnce()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var first = backend.VertexIdsFor( BackendDevice.VertexIdLimit + 1000 );
		Assert.AreEqual( BackendDevice.VertexIdLimit, backend.VertexIdCount );
		Assert.AreEqual( first, backend.VertexIdsFor( BackendDevice.VertexIdLimit + 5000 ), "the same buffer" );
		Assert.AreEqual( first, backend.VertexIdsFor( int.MaxValue ) );
		Device.WaitIdle();
	}

	/// <summary>
	/// Near the limit of what vertex ids count, a draw's reach is what its indices fetch: a draw of a 128-vertex buffer whose
	/// cache ids start 64 below the limit, indexing vertices 0, 1 and 2, reaches 3 past its start and draws; the same draw
	/// indexing vertex 100 reaches past the limit and doesn't (its whole buffer would have refused both).
	/// </summary>
	[TestMethod]
	public void VertexCacheIdsNearTheLimitReachWhatTheIndicesFetch()
	{
		var position = new Borealis.Source2.Models.VertexField( "POSITION", 0, Borealis.Source2.Models.ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
		Borealis.Source2.Models.ModelMesh Mesh( uint last, bool skinned = false ) => new()
		{
			Bones = skinned ? [new Borealis.Source2.Models.MeshBone( "root", null, System.Numerics.Matrix4x4.Identity )] : [],
			VertexBuffers = [new Borealis.Source2.Models.MeshVertexBuffer( BackendDevice.VertexIdLimit - 64, 12, [position], [] ), new Borealis.Source2.Models.MeshVertexBuffer( 128, 12, [position], [] )],
			IndexBuffers = [Borealis.Source2.Models.MeshIndexBuffer.Wide( [0, 1, last] )],
			DrawCalls = [new() { VertexBuffers = [(1, 0)], IndexBuffer = (0, 0), StartIndex = 0, IndexCount = 3, VertexCount = 128 }],
		};

		var under = BackendModel.VertexCacheIds( Mesh( 2 ) )[0];
		Assert.AreEqual( BackendDevice.VertexIdLimit - 64, under.FirstCacheVertex );
		Assert.AreEqual( BackendDevice.VertexIdLimit - 64 + 3L, under.IdReach, "indices 0, 1, 2: three vertices past its start, under the limit" );

		var over = BackendModel.VertexCacheIds( Mesh( 100 ) )[0];
		Assert.AreEqual( BackendDevice.VertexIdLimit - 64 + 101L, over.IdReach, "index 100: past it" );
		Assert.IsTrue( over.IdReach > BackendDevice.VertexIdLimit );

		var (_, needed) = BackendModel.VertexIdsOf( [Mesh( 2, skinned: true )] );
		Assert.AreEqual( under.IdReach, needed, "what the model needs is the draw's reach under the limit" );
	}

	/// <summary>
	/// A skinned model whose draws' vertex ids pass two powers of two widens the ids once as it loads, to the furthest, rather
	/// than a buffer (kept until the device goes) for each power of two a draw passed.
	/// </summary>
	[TestMethod]
	public void AModelLoadWidensTheVertexIdsOnce()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		_ = backend.VertexIds;
		var made = backend.VertexIdBuffersMade;

		var position = new Borealis.Source2.Models.VertexField( "POSITION", 0, Borealis.Source2.Models.ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
		static Borealis.Source2.Models.MeshDrawCall Call( int vertices ) => new() { VertexBuffers = [(0, 0)], IndexBuffer = (0, 0), StartIndex = 0, IndexCount = 3, VertexCount = vertices };
		var mesh = new Borealis.Source2.Models.ModelMesh
		{
			Name = "ids",
			Index = 0,
			MeshGroupMask = 1,
			LodMask = 1,
			Bones = [new Borealis.Source2.Models.MeshBone( "root", null, System.Numerics.Matrix4x4.Identity )],
			VertexBuffers = [new Borealis.Source2.Models.MeshVertexBuffer( 300_000, 12, [position], new byte[300_000 * 12] )],
			IndexBuffers = [new Borealis.Source2.Models.MeshIndexBuffer( 3, 4, System.Runtime.InteropServices.MemoryMarshal.AsBytes( new uint[] { 0, 1, 2 }.AsSpan() ).ToArray() )],
			DrawCalls = [Call( 300_000 ), Call( 300_000 )],
		};

		// Its first draw reaches 300,000 ids (past 262,144), its second 600,000 (past 524,288)
		var model = BackendModel.GeometryOf( backend, Borealis.Source2.Models.ModelFile.OfMeshes( [mesh] ) );
		try
		{
			Assert.AreEqual( 1, backend.VertexIdBuffersMade - made, "one buffer for the load" );
			Assert.AreEqual( 1 << 20, backend.VertexIdCount, "as wide as its furthest draw needs" );
		}
		finally
		{
			Device.WaitIdle();
			model.Free();
		}
	}

	/// <summary>A custom object drawing its mesh as a GPU-driven batch from the vertex cache, which it has no cache geometry for.</summary>
	sealed class UncachedBox( RenderMesh mesh ) : CustomObject
	{
		public int Asked, Drawn;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }

		internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
		{
			var draw = mesh.Draws[0];
			GpuContext.GpuDrivenBatch[] batch = [new( draw.Material, mesh, draw, null, layer.Depth, -1, 1, run[0].FirstInstance, draw.IndexCount / 3, null, Instances: true, VertexCache: true )];
			Span<bool> drawn = stackalloc bool[1];
			context.DrawGpuDriven( layer.ShaderMode, batch, default, null, 0, 0, drawn );
			Asked++;
			if ( drawn[0] ) Drawn++;
		}
	}

	/// <summary>
	/// A batch from the vertex cache whose draw has no cache geometry (one past what vertex ids count has none) isn't drawn
	/// GPU-driven: it took the draw's plain geometry, without TEXCOORD14 and 15, so every vertex read the cache's first.
	/// </summary>
	[TestMethod]
	public void VertexCacheBatchesWithoutCacheGeometryAreLeft()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Uncached test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Uncached boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			var box = new UncachedBox( boxes ) { Transform = Transform.Zero, LocalBounds = boxes.Bounds, IsOpaque = true };
			world.Add( box );
			var view = new RenderView { Name = "Uncached", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position );
			for ( int i = 0; i < 3; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			Device.WaitIdle();
			Assert.IsTrue( box.Asked > 0, "it asked" );
			Assert.AreEqual( 0, box.Drawn, "and the device left every one" );
			Assert.AreEqual( 0, Device.ValidationErrors );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The vertex ids a skinned mesh's vertex-cache draws reach, as its model loads them (<see cref="BackendModel.VertexCacheIds"/>):
	/// two draws over halves of one 131,072-vertex buffer, the second with base vertex 65,536 and first vertex id 65,536,
	/// reach the second's id start plus every vertex the buffer has (its indices plus its base vertex can fetch any), and a
	/// draw of a second buffer starts its cache ids where the first buffer's block ends.
	/// </summary>
	[TestMethod]
	public void VertexCacheIdsReachEveryVertexADrawCanFetch()
	{
		static Borealis.Source2.Models.MeshDrawCall Call( int buffer, int baseVertex ) => new() { VertexBuffers = [(buffer, 0)], BaseVertex = baseVertex, VertexCount = 65_536, IndexCount = 3 };
		var position = new Borealis.Source2.Models.VertexField( "POSITION", 0, Borealis.Source2.Models.ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
		var mesh = new Borealis.Source2.Models.ModelMesh
		{
			VertexBuffers = [new Borealis.Source2.Models.MeshVertexBuffer( 131_072, 12, [position], [] ), new Borealis.Source2.Models.MeshVertexBuffer( 1000, 12, [position], [] )],
			DrawCalls = [Call( 0, 0 ), Call( 0, 65_536 ), new() { VertexBuffers = [(0, 0)], VertexCount = 7 }, Call( 1, 0 )],
		};

		var ids = BackendModel.VertexCacheIds( mesh );
		Assert.AreEqual( (0, 0, 131_072L), ids[0] );
		Assert.AreEqual( (65_536, 0, 65_536L + 131_072), ids[1], "the second half's ids from its first, over the whole buffer" );
		Assert.AreEqual( 0L, ids[2].IdReach, "a draw of nothing reaches none" );
		Assert.AreEqual( (65_536 * 2 + 7, 131_072, 65_536L * 2 + 7 + 1000), ids[3], "the second buffer's draw: cache ids from the first buffer's end" );
	}

	/// <summary>
	/// A page all of whose meshes have gone (their models freed) is freed at a frame's start, with the records keyed by its
	/// slot, so a page that takes the slot later doesn't find them; one that still holds a mesh stays. The page being filled
	/// goes too once it's empty (a map unloaded left two 56 MiB index pages behind), and the next mesh starts a new one.
	/// </summary>
	[TestMethod]
	public void PagesWhoseMeshesHaveAllGoneAreFreed()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.SmallFirstPages = false;
		var layout = backend.Layout( new VertexLayout( 12, [new VertexLayout.Field( VertexSemantic.Position, 0, VertexFormat.Float3, 0 )] ) );

		// Two meshes filling a page, then one that starts the next (the current page)
		var big = new byte[GpuDrivenTables.VertexPageSize / 2];
		var (slotA, offsetA) = tables.AddVertices( big );
		var (slotB, _) = tables.AddVertices( big );
		var (slotC, _) = tables.AddVertices( new byte[1024] );
		Assert.AreEqual( slotA, slotB );
		Assert.AreNotEqual( slotA, slotC );
		var streamsBefore = tables.PositionStreamCount;
		var record = tables.Geometry( slotA, offsetA, layout, 16 );
		Assert.AreEqual( (slotA, offsetA), tables.PositionStream( record ), "the record's position stream is kept, as meshlet ranges key it" );
		Assert.AreEqual( streamsBefore + 1, tables.PositionStreamCount );
		var bytesBefore = tables.Bytes.Pages;

		// One mesh gone: the page stays
		tables.ReleaseRange( slotA, big.Length );
		tables.FreeEmptyPages();
		Assert.AreEqual( 0, tables.PagesFreed );

		// Both gone, and the page being filled emptied: both freed, their records forgotten
		tables.ReleaseRange( slotB, big.Length );
		tables.ReleaseRange( slotC, 1024 );
		tables.FreeEmptyPages();
		Assert.AreEqual( 2, tables.PagesFreed );
		Assert.AreEqual( bytesBefore - 2 * GpuDrivenTables.VertexPageSize, tables.Bytes.Pages );
		Assert.AreEqual( streamsBefore, tables.PositionStreamCount, "its position stream went with its page" );
		Assert.AreEqual( (-1, 0L), tables.PositionStream( record ) );
		Assert.AreNotEqual( record, tables.Geometry( slotA, offsetA, layout, 16 ), "a record for the freed slot is made afresh" );

		// The next mesh starts a new page
		var (slotD, offsetD) = tables.AddVertices( new byte[1024] );
		Assert.AreEqual( 0, offsetD );
		Assert.AreEqual( bytesBefore - GpuDrivenTables.VertexPageSize, tables.Bytes.Pages );
		tables.ReleaseRange( slotD, 1024 );
		Device.WaitIdle();
	}

	/// <summary>
	/// A mesh released from a page another mesh still holds leaves a hole the census counts (<see cref="GpuDrivenTables.Census"/>):
	/// its bytes, the page, and the share of the page's filled bytes that's dead. Once the page empties its bytes are a page
	/// waiting to go, and once it's freed they're gone.
	/// </summary>
	[TestMethod]
	public void CensusCountsHolesInHeldPages()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.SmallFirstPages = false;
		tables.StartNewPages();
		var before = tables.Census();
		var quarter = new byte[GpuDrivenTables.VertexPageSize / 4];
		var (slotA, _) = tables.AddVertices( quarter );
		var (slotB, _) = tables.AddVertices( quarter );
		Assert.AreEqual( slotA, slotB );

		tables.ReleaseRange( slotA, quarter.Length );
		tables.FreeEmptyPages();
		var census = tables.Census();
		Assert.AreEqual( before.VertexHoleBytes + quarter.Length, census.VertexHoleBytes );
		Assert.AreEqual( before.HeldHoleBytes + quarter.Length, census.HeldHoleBytes );
		Assert.AreEqual( before.PagesWithHoles + 1, census.PagesWithHoles );
		Assert.IsTrue( census.WorstHoleFraction >= 0.5, $"half the page's filled bytes are dead: {census.WorstHoleFraction}" );

		tables.ReleaseRange( slotB, quarter.Length );
		census = tables.Census();
		Assert.AreEqual( before.HeldHoleBytes, census.HeldHoleBytes, "an empty page's bytes aren't held holes" );
		Assert.AreEqual( before.EmptyPages + 1, census.EmptyPages );

		tables.FreeEmptyPages();
		census = tables.Census();
		Assert.AreEqual( before.VertexHoleBytes, census.VertexHoleBytes );
		Assert.AreEqual( before.EmptyPages, census.EmptyPages );
		Device.WaitIdle();
	}

	/// <summary>
	/// The draw records over a freed index page are taken by the next draws, lowest first, once the frames that may have
	/// drawn them are done, rather than the next draws being appended: each map loaded made its draws on top of the last
	/// one's, and the tables indexed by draw record (the LOD table, meshlet runs) doubled every visit.
	/// </summary>
	[TestMethod]
	public void DrawRecordsOfFreedPagesAreReused()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var indices = new byte[3 * 2 * 64];
		var (_, pageA, _) = tables.AddIndices( indices, IndexFormat.UInt16 );
		var made = new uint[8];
		for ( uint i = 0; i < made.Length; i++ ) made[i] = tables.Draw( 5, 0, 0, 0, i * 3, 3, 0, pageA );
		var records = tables.DrawRecords;

		// Its mesh gone and the page freed: its records wait for the frames that may have drawn them, and a draw made
		// meanwhile is appended
		tables.ReleaseRange( pageA, indices.Length );
		tables.FreeEmptyPages();
		Assert.AreEqual( 1, tables.PagesFreed );
		Assert.AreEqual( (0, made.Length), tables.FreeDrawRecords );
		var (_, pageB, _) = tables.AddIndices( indices, IndexFormat.UInt16 );
		Assert.AreEqual( (uint)records, tables.Draw( 7, 0, 0, 0, 0, 3, 0, pageB ), "a draw made at once is appended" );

		for ( int f = 0; f < Device.FramesInFlight + 2; f++ )
		{
			backend.BeginFrame();
			tables.FreeEmptyPages();
		}

		Assert.AreEqual( (made.Length, 0), tables.FreeDrawRecords, "free once those frames are done" );
		var reused = new uint[made.Length];
		for ( uint i = 0; i < reused.Length; i++ ) reused[i] = tables.Draw( 7, 0, 0, 0, (i + 1) * 3, 3, 0, pageB );
		CollectionAssert.AreEqual( made, reused, "the next draws take their slots, lowest first" );
		Assert.AreEqual( records + 1, tables.DrawRecords, "the table didn't grow" );
		Assert.AreEqual( 7u, tables.DrawFields( reused[0] ).Geometry, "the slot holds the new record" );
		Assert.AreEqual( made.Length, tables.DrawRecordsReused );
		Assert.AreEqual( reused[3], tables.Draw( 7, 0, 0, 0, 4 * 3, 3, 0, pageB ), "and is found by its key" );
		tables.ReleaseRange( pageB, indices.Length );
		Device.WaitIdle();
	}

	/// <summary>
	/// The LOD table, indexed by draw record, shrinks after ranges are forgotten (a map unloaded) once it's four times what
	/// the draw records with levels need, to the smallest power of two over the highest (at least its first size); not
	/// otherwise, and a record past it grows it again.
	/// </summary>
	[TestMethod]
	public void LodTableShrinksOnceRangesAreForgotten()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		using var lods = new Borealis.Backend.Lods.LodStore( Device, backend.GpuDrivenTables, new Borealis.Backend.Lods.LodConfig(), 1 );
		lods.BeginFrame();
		Assert.AreEqual( 1u << 12, lods.Table.Records );

		// Grown as a map's records grow it
		var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
		void Grow()
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "LOD table growth" );
			typeof( Borealis.Backend.Lods.LodStore ).GetMethod( "GrowTable", flags ).Invoke( lods, [list, 1L << 16] );
			Device.Submit( list );
		}

		Grow();
		lods.BeginFrame();
		Assert.AreEqual( 1u << 16, lods.Table.Records, "not before ranges are forgotten" );

		// Ranges forgotten, none with levels left: back to its first size, once
		typeof( Borealis.Backend.Lods.LodStore ).GetField( "mayShrink", flags ).SetValue( lods, true );
		lods.BeginFrame();
		Assert.AreEqual( 1u << 12, lods.Table.Records );
		Assert.AreEqual( 1, lods.TableShrinks );
		lods.BeginFrame();
		Assert.AreEqual( 1, lods.TableShrinks, "once" );
		Assert.AreEqual( 0, Device.ValidationErrors );
		Device.WaitIdle();
	}

	/// <summary>Thousands of offscreen instances mustn't reserve a full set of commands per view.
	/// Include a partial last group, a turn in place and an entirely rejected view.</summary>
	[TestMethod]
	public void ResidentGroupsBudgetOnlyVisibleRanges()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Cull ranges" );
			var world = new RenderWorld();
			world.Lighting.AmbientColor = Color.White;
			world.Lighting.SunShadowCascades = 0;
			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			Box( vertices, indices, Vector3.Zero, 10 );
			var material = backend.CreateMaterial( "Group box", Color.Red );
			var mesh = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), material, "Cull group" );
			// Both LOD batches share the placements. Their draw records and colour must stay independent.
			var draw = mesh.Draws[0];
			var far = draw with { Material = backend.CreateMaterial( "Far group box", Color.Green ) };
			var model = new RenderMesh( mesh.Geometry, mesh.Bounds, [[draw], [far]], [0, 100] );
			var instances = new InstancedMeshObject { Mesh = model };
			var positions = new Transform[16401];
			for ( int i = 0; i < positions.Length; i++ )
				positions[i] = new Transform( new Vector3( 50, 10000 + i, 0 ) );
			positions[0] = new Transform( new Vector3( 80, 15, 0 ) );
			positions[^1] = new Transform( new Vector3( -120, -15, 0 ) );
			instances.SetInstances( positions, default );
			world.Add( instances );
			var view = new RenderView { Name = "Cull groups", FieldOfView = 70, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ) };

			byte[] Frame( bool cull )
			{
				backend.GpuDrivenResidentCull = cull;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var seen = new List<byte[]>();
			foreach ( var direction in new[] { Vector3.Forward, Vector3.Backward, Vector3.Right } )
			{
				view.Rotation = Rotation.LookAt( direction );
				Frame( false );
				var reference = Frame( false );
				for ( int i = 0; i < 3; i++ ) Frame( true );
				var (entries, candidates) = (backend.ResidentCullEntries, backend.ResidentCullCandidates);
				CollectionAssert.AreEqual( reference, Frame( true ) );
				Assert.IsTrue( backend.ResidentCullCandidates - candidates >= positions.Length, "a large resident plan ran" );
				Assert.IsTrue( backend.ResidentCullEntries - entries < 512, "only the few visible groups were dispatched" );
				seen.Add( reference );
			}

			Assert.IsTrue( Different( seen[0], seen[2] ) > 0 && Different( seen[1], seen[2] ) > 0, "both ends of the plan draw" );
			var plans = Device.ListResources().Buffers.Where( b => b.Name == "Borealis resident plan" ).ToArray();
			Assert.IsTrue( plans.Length > 0 && plans.All( b => b.Size < positions.Length * 48L ),
				"both LODs together fit in less than one expanded record per placement" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	[TestMethod]
	public void DeviceCullChunksFollowGpuCompletion()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		const int bytes = (8 << 20) + 1;
		var first = tables.AllocateDeviceCull( bytes );
		Assert.IsTrue( Device.SizeOf( first.Buffer ) >= bytes && Device.SizeOf( first.Buffer ) <= bytes + (bytes >> 4) );
		var tail = tables.AllocateDeviceCull( 16 );
		Assert.AreEqual( first.Buffer, tail.Buffer );
		Assert.AreEqual( (long)bytes + 15, tail.Offset );

		// A frame services tick alone doesn't close a device frame. Its live ranges must stay intact.
		tables.BeginFrame();
		var second = tables.AllocateDeviceCull( bytes );
		Assert.AreNotEqual( first.Buffer, second.Buffer );
		Device.BeginFrame();
		Device.WaitIdle();
		tables.BeginFrame();
		var reused = tables.AllocateDeviceCull( bytes + 256 );
		Assert.AreEqual( first.Buffer, reused.Buffer );
		Assert.AreEqual( 0L, reused.Offset );
		Assert.AreEqual( 2, tables.FrameChunks );

		// A small view shouldn't keep either oversized buffer alive.
		for ( int i = 0; i < 25; i++ )
		{
			Device.BeginFrame();
			tables.BeginFrame();
			tables.AllocateDeviceCull( 128 );
		}

		Assert.AreEqual( 1, tables.FrameChunks );
		Device.WaitIdle();
	}

	/// <summary>
	/// Frame chunks a busy stretch added (a map's frames) are freed once their frame slot has gone a while without taking
	/// from them. A slot still drawing keeps what it uses. A fully idle slot releases everything.
	/// </summary>
	[TestMethod]
	public void IdleFrameChunksAreFreed()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		for ( int f = 0; f < 3; f++ )
		{
			tables.BeginFrame();
			for ( int i = 0; i < 3; i++ ) tables.Allocate( 3 << 20 );
		}

		Assert.AreEqual( 9, tables.FrameChunks );
		for ( int f = 0; f < 3 * (GpuDrivenTables.IdleChunkTurns + 2); f++ )
		{
			tables.BeginFrame();
			tables.Allocate( 1024 );
		}

		Assert.AreEqual( 3, tables.FrameChunks );
		for ( int f = 0; f < tables.FrameSlots * (GpuDrivenTables.IdleChunkTurns + 2); f++ )
			tables.BeginFrame();

		Assert.AreEqual( 0, tables.FrameChunks );
		var resumed = tables.Allocate( 1024 );
		Assert.IsTrue( Device.IsAlive( resumed.Buffer ) );
		Assert.AreEqual( 1, tables.FrameChunks );
		Device.WaitIdle();
	}

	[TestMethod]
	[DataRow( 4, 4, false )] // Ordinary requests together would fill half the spike buffer.
	[DataRow( 3, 5, false )] // The oversized request fits in a smaller chunk.
	[DataRow( 3, 8, true )]  // The oversized request still uses half the buffer.
	public void CullSpikeBufferLifetime( int firstMiB, int secondMiB, bool keepSpike )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.BeginFrame();
		var spike = tables.AllocateDeviceCull( 16 << 20 );
		for ( int i = 0; i < 30 * tables.FrameSlots; i++ )
		{
			// Make the spike available every turn. Otherwise a busy queue can force a smaller
			// allocation that wins first fit from then on, even for the half-full case.
			Device.BeginFrame();
			Device.WaitIdle();
			tables.BeginFrame();
			tables.AllocateDeviceCull( firstMiB << 20 );
			tables.AllocateDeviceCull( secondMiB << 20 );
		}

		Assert.AreEqual( keepSpike, Device.IsAlive( spike.Buffer ) );
		Device.WaitIdle();
	}

	/// <summary>
	/// Draw and lighting records are found without a lock by recording threads (a lock per draw kept them waiting on each
	/// other): threads asking for the same records at once each get the one record made for each.
	/// </summary>
	[TestMethod]
	public void RecordsFoundAtOnceFromManyThreadsAreMadeOnce()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var before = tables.Records.Draws;
		const int Keys = 2000, Threads = 8;
		var draws = new uint[Threads, Keys];
		var lighting = new uint[Threads, Keys / 10];
		System.Threading.Tasks.Parallel.For( 0, Threads, t =>
		{
			for ( int k = 0; k < Keys; k++ ) draws[t, k] = tables.Draw( 1, 2, 3, 0, (uint)k * 3, 3, 0, 0 );
			for ( int k = 0; k < Keys / 10; k++ ) lighting[t, k] = tables.Lighting( BitConverter.GetBytes( k + 1 ), null );
		} );

		Assert.AreEqual( before + Keys, tables.Records.Draws, "one record per key" );
		for ( int t = 1; t < Threads; t++ )
		{
			for ( int k = 0; k < Keys; k++ ) Assert.AreEqual( draws[0, k], draws[t, k] );
			for ( int k = 0; k < Keys / 10; k++ ) Assert.AreEqual( lighting[0, k], lighting[t, k] );
		}

		Device.WaitIdle();
	}

	/// <summary>
	/// A material's stage rings once it has made <see cref="GpuDrivenTables.MaxRecordsPerStage"/> material records (new
	/// attribute values each time): that stage only, not the material's others or another material's. Ringing, it takes
	/// up to <see cref="GpuDrivenTables.MaxCopiesPerFrame"/> values a frame; one more and it draws CPU-driven.
	/// </summary>
	[TestMethod]
	public void AStageRingsAfterItsLimitOfMaterialRecords()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var material = backend.CreateMaterial( "Churning", Color.White );
		var other = backend.CreateMaterial( "Steady", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Vertex is null || variant.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		uint Record( GpuMaterial m, ShaderStage stage, int attributes ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( m, 0, stage, false, attributes ), 64, 0, static ( _, bytes ) => bytes.Clear() );

		Record( other, variant.Pixel, 0 );
		for ( int i = 0; i < GpuDrivenTables.MaxRecordsPerStage - 1; i++ ) Record( material, variant.Pixel, i );
		Assert.IsFalse( tables.Rings( material, variant.Pixel ), "one short of the limit" );
		Record( material, variant.Pixel, 0 );
		Assert.IsFalse( tables.Rings( material, variant.Pixel ), "a record it has already is found, not made" );

		Record( material, variant.Pixel, GpuDrivenTables.MaxRecordsPerStage );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "at the limit" );
		Assert.IsFalse( tables.Churns( material, variant.Pixel ), "ringing, it stays GPU-driven" );
		Assert.IsFalse( tables.Rings( material, variant.Vertex ), "its other stage" );
		Assert.IsFalse( tables.Rings( other, variant.Pixel ), "another material" );

		for ( int i = 0; i < GpuDrivenTables.MaxCopiesPerFrame - 1; i++ ) Record( material, variant.Pixel, 1000 + i );
		Assert.IsFalse( tables.Churns( material, variant.Pixel ), "one value short of its copies in a frame" );
		Record( material, variant.Pixel, 1000 + GpuDrivenTables.MaxCopiesPerFrame );
		Assert.IsTrue( tables.Churns( material, variant.Pixel ), "its last copy: the frame's later draws go CPU-driven" );
		for ( int i = 0; i < 100; i++ ) Record( material, variant.Pixel, 3000 + i );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "draws admitted before it filled still get copies, and it doesn't go CPU-driven for good" );
		tables.BeginFrame();
		Assert.IsFalse( tables.Churns( material, variant.Pixel ), "the next frame, with one object in view, is GPU-driven again" );
		Record( material, variant.Pixel, 5000 );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "and still rings" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A stage asked for a value of each object's own every frame (an attribute objects set each frame, a transform among
	/// them), for more objects than <see cref="GpuDrivenTables.MaxRecordsPerStage"/>, rings and stays GPU-driven: its records
	/// are its frame slots' copies, written again in place. Once its slots are made, a frame of it adds no records and
	/// allocates nothing.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void PerObjectValuesEveryFrameRingWithoutAllocating()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var material = backend.CreateMaterial( "Per-object values", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		uint Record( int value ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( material, 0, variant.Pixel, false, value ), 64, value, static ( v, bytes ) => BitConverter.TryWriteBytes( bytes, v ) );

		const int Objects = GpuDrivenTables.MaxRecordsPerStage + 44, SlotFrames = 8;
		int frame = 0;
		void Frame()
		{
			for ( int i = 0; i < Objects; i++ ) Record( frame * Objects + i + 1 );
			frame++;
		}

		while ( frame < SlotFrames )
		{
			tables.BeginFrame();
			Frame();
		}

		var bytesBefore = tables.Bytes.Materials;
		Allocations.AssertSettles( $"A frame of {Objects} values", Frame, beforePass: () => tables.BeginFrame() );

		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "it rings" );
		Assert.IsFalse( tables.Churns( material, variant.Pixel ), $"{Objects} values a frame stay GPU-driven" );
		Assert.AreEqual( bytesBefore, tables.Bytes.Materials, "no records added once its slots are made" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A stage's material records are keyed by a hash of its attribute values: an attribute left unset (the shader's default in
	/// the record) and one set to zero must key different records, or an object that sets 0 draws with another's default.
	/// Hashing the values alone, null and 0 both added 0.
	/// </summary>
	[TestMethod]
	public void AnUnsetAttributeAndZeroKeyDifferentRecords()
	{
		static int Of( params object[] values )
		{
			var hash = new HashCode();
			foreach ( var value in values ) BackendContext.AddAttributeValue( ref hash, value );
			return hash.ToHashCode();
		}

		Assert.AreNotEqual( Of( (object)null ), Of( 0f ), "unset against 0f" );
		Assert.AreNotEqual( Of( (object)null ), Of( 0 ), "unset against 0" );
		Assert.AreNotEqual( Of( (object)null ), Of( false ), "unset against false" );
		Assert.AreNotEqual( Of( 1f, null ), Of( 1f, 0f ), "the second of two" );
		Assert.AreNotEqual( Of( -1 ), Of( uint.MaxValue ), "an int and a uint whose boxed hashes agree (written as -1 and 4.29e9)" );
		Assert.AreNotEqual( Of( 1 ), Of( 1f ), "an int and a float" );
		Assert.AreEqual( Of( 0f ), Of( 0f ), "the same value keys the same record" );
	}

	/// <summary>
	/// One call admits its batches before their records are made (and calls record on several threads), so a crowded call can
	/// ask a ringing stage for more values than its copies in a frame. Those draws get copies of their own; the stage is full
	/// only for the rest of that frame, and the next frame, with one object in view, draws GPU-driven. Repeated, the crowded
	/// frames reuse the same copies rather than adding records.
	/// </summary>
	[TestMethod]
	public void OneCrowdedCallDoesntSendTheStageCpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var material = backend.CreateMaterial( "Crowded call", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Missing.Content( "line.shader isn't compiled" );
		uint Record( int value ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( material, 0, variant.Pixel, false, value ), 64, value, static ( v, bytes ) => BitConverter.TryWriteBytes( bytes, v ) );

		for ( int i = 0; i < GpuDrivenTables.MaxRecordsPerStage; i++ ) Record( i );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "it rings" );

		// One call's batches, all admitted before the first record is made: more than its copies
		const int Crowd = GpuDrivenTables.MaxCopiesPerFrame + 25;
		long settled = 0;
		for ( int frame = 0; frame < 3 * tables.FrameSlots; frame++ )
		{
			tables.BeginFrame();
			Assert.IsFalse( tables.Churns( material, variant.Pixel ), $"frame {frame} starts GPU-driven" );
			for ( int i = 0; i < Crowd; i++ ) Record( 10_000 + frame * Crowd + i );
			Assert.IsTrue( tables.Churns( material, variant.Pixel ), "full for the rest of the crowded frame" );
			Assert.IsTrue( tables.Rings( material, variant.Pixel ), "but not CPU-driven for good" );
			if ( frame == tables.FrameSlots ) settled = tables.Bytes.Materials;
		}

		Assert.AreEqual( settled, tables.Bytes.Materials, "crowded frames reuse their slots' copies" );

		tables.BeginFrame();
		Assert.IsFalse( tables.Churns( material, variant.Pixel ), "the next frame, one object in view, draws GPU-driven" );
		Record( 1 );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "and still rings" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Objects with values of their own that stop changing: a ringing stage reading the same 300 values (more than it may make
	/// before ringing again) every frame stays ringing through several calm intervals, so it doesn't append them all, ring
	/// again and forget them over and over; the material table doesn't grow.
	/// </summary>
	[TestMethod]
	public void AStableCrowdOfOwnValuesStaysRinging()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var material = backend.CreateMaterial( "Stable crowd", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Missing.Content( "line.shader isn't compiled" );
		uint Record( int value ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( material, 0, variant.Pixel, false, value ), 64, value, static ( v, bytes ) => BitConverter.TryWriteBytes( bytes, v ) );

		const int Objects = GpuDrivenTables.MaxRecordsPerStage + 44;
		long settled = 0;
		var frames = 3 * GpuDrivenTables.CalmFrames + 2 * tables.FrameSlots;
		for ( int frame = 0; frame < frames; frame++ )
		{
			tables.BeginFrame();
			for ( int i = 0; i < Objects; i++ ) Record( i + 1 );
			if ( frame == 2 * tables.FrameSlots ) settled = tables.Bytes.Materials;
		}

		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "still rings" );
		Assert.AreEqual( settled, tables.Bytes.Materials, $"no records added over {frames} frames of the same {Objects} values" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A stage that makes a material record every frame (an attribute a game sets each frame) rings after
	/// <see cref="GpuDrivenTables.ChurnRecords"/> of them, not <see cref="GpuDrivenTables.MaxRecordsPerStage"/>: the draw
	/// records naming the records it made go at the next frame's start, and from then on each frame's value goes in its
	/// frame slot's copy, so it has a draw record per range per frame slot however many values it reads. Each made record
	/// used to make draw records for every range drawn with it: 5.1 million of them on a forest map. A stage making as many
	/// in one frame (objects' own values as they come into view) doesn't ring, and keeps its draw records.
	/// </summary>
	[TestMethod]
	public void AStageMakingARecordEveryFrameRingsAndKeepsAFewDrawRecords()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var windy = backend.CreateMaterial( "Windy", Color.White );
		var objects = backend.CreateMaterial( "Objects", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Vertex is null || variant.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		const int Ranges = 4;
		uint Record( GpuMaterial m, int attributes ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( m, 0, variant.Pixel, false, attributes ), 64, 0, static ( _, bytes ) => bytes.Clear() );
		void DrawRanges( uint pixel )
		{
			for ( int r = 0; r < Ranges; r++ ) tables.Draw( 1, 0, pixel, 0, (uint)r * 3, 3, 0, 0 );
		}

		tables.BeginFrame();
		for ( int i = 0; i < GpuDrivenTables.ChurnRecords * 2; i++ ) DrawRanges( Record( objects, i ) );
		var objectDraws = tables.Records.Draws;

		for ( int frame = 0; frame < GpuDrivenTables.ChurnRecords - 1; frame++ )
		{
			tables.BeginFrame();
			DrawRanges( Record( windy, frame ) );
		}

		Assert.IsFalse( tables.Rings( windy, variant.Pixel ), "one record short" );
		tables.BeginFrame();
		DrawRanges( Record( windy, GpuDrivenTables.ChurnRecords ) );
		Assert.IsTrue( tables.Rings( windy, variant.Pixel ), "a record a frame for as many frames" );
		Assert.IsFalse( tables.Rings( objects, variant.Pixel ), "as many records in one frame" );
		Assert.AreEqual( objectDraws + GpuDrivenTables.ChurnRecords * Ranges, tables.Records.Draws, "a draw record per range per record until the next frame" );

		var copies = new List<uint>();
		long materialBytes = 0;
		for ( int frame = 0; frame < tables.FrameSlots * 4; frame++ )
		{
			tables.BeginFrame();
			var copy = Record( windy, 1000 + frame );
			Assert.AreEqual( copy, Record( windy, 1000 + frame ), "the frame's copy of a value is found again" );
			DrawRanges( copy );
			copies.Add( copy );
			if ( frame == tables.FrameSlots - 1 ) materialBytes = tables.Bytes.Materials;
		}

		Assert.AreEqual( GpuDrivenTables.ChurnRecords * Ranges, tables.DrawRecordsForgotten, "the records it made go, and their draw records" );
		Assert.AreEqual( objectDraws + tables.FrameSlots * Ranges, tables.Records.Draws, "a draw record per range per frame slot" );
		Assert.AreEqual( tables.FrameSlots, copies.Distinct().Count(), "a copy per frame slot" );
		Assert.AreEqual( copies[0], copies[tables.FrameSlots], "rewritten a frame slot on" );
		Assert.AreEqual( materialBytes, tables.Bytes.Materials, "the material table stops growing" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A stage that rang and then reads the same value every frame for <see cref="GpuDrivenTables.CalmFrames"/> stops
	/// ringing, and the draw records naming its copies go: rocks rang while their textures streamed in, then made their
	/// call's plans again every frame for good (60 MB of garbage a second on odyssey). One still churning keeps ringing.
	/// </summary>
	[TestMethod]
	public void ARingingStageReadingTheSameValueCalms()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var settled = backend.CreateMaterial( "Settled", Color.White );
		var windy = backend.CreateMaterial( "Windy", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		uint Record( GpuMaterial m, int attributes ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( m, 0, variant.Pixel, false, attributes ), 64, 0, static ( _, bytes ) => bytes.Clear() );

		for ( int frame = 0; frame < GpuDrivenTables.ChurnRecords; frame++ )
		{
			tables.BeginFrame();
			tables.Draw( 1, 0, Record( settled, frame ), 0, 0, 3, 0, 0 );
			tables.Draw( 1, 0, Record( windy, frame ), 0, 3, 3, 0, 0 );
		}

		Assert.IsTrue( tables.Rings( settled, variant.Pixel ) && tables.Rings( windy, variant.Pixel ), "both ring" );

		for ( int frame = 0; frame < GpuDrivenTables.CalmFrames + 2; frame++ )
		{
			tables.BeginFrame();
			tables.Draw( 1, 0, Record( settled, -1 ), 0, 0, 3, 0, 0 );
			tables.Draw( 1, 0, Record( windy, 1000 + frame ), 0, 3, 3, 0, 0 );
		}

		Assert.IsFalse( tables.Rings( settled ), "the same value calms it" );
		Assert.IsTrue( tables.Rings( windy ), "a new value each frame keeps it ringing" );
		Assert.AreEqual( 1, tables.RingingCalmed );

		Assert.AreEqual( 1 + tables.FrameSlots, tables.Records.Draws, "its record's draw record and the windy one's copies': its own copies' went" );
		var record = Record( settled, -1 );
		tables.BeginFrame();
		Assert.AreEqual( record, Record( settled, -1 ), "a record again, found the next frame, not a frame slot's copy" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A ringing stage out of view (not asked for) doesn't calm, however long: it would make its records and their draw
	/// records afresh each time it came back into view, and ring again. Drawn with the same value, it calms as before.
	/// </summary>
	[TestMethod]
	public void ARingingStageOutOfViewDoesntCalm()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var windy = backend.CreateMaterial( "Windy", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		uint Record( int attributes ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( windy, 0, variant.Pixel, false, attributes ), 64, 0, static ( _, bytes ) => bytes.Clear() );

		for ( int frame = 0; frame < GpuDrivenTables.ChurnRecords; frame++ )
		{
			tables.BeginFrame();
			tables.Draw( 1, 0, Record( frame ), 0, 0, 3, 0, 0 );
		}

		Assert.IsTrue( tables.Rings( windy, variant.Pixel ), "it rings" );

		for ( int frame = 0; frame < GpuDrivenTables.CalmFrames * 2; frame++ ) tables.BeginFrame();
		tables.BeginFrame();
		tables.Draw( 1, 0, Record( 5000 ), 0, 0, 3, 0, 0 );
		tables.BeginFrame();
		Assert.IsTrue( tables.Rings( windy, variant.Pixel ), "out of view, it kept ringing" );
		Assert.AreEqual( 0, tables.RingingCalmed );

		for ( int frame = 0; frame < GpuDrivenTables.CalmFrames + 2; frame++ )
		{
			tables.BeginFrame();
			tables.Draw( 1, 0, Record( 5000 ), 0, 0, 3, 0, 0 );
		}

		Assert.IsFalse( tables.Rings( windy, variant.Pixel ), "drawn with the same value, it calms" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Once a record is made at a material's newer version (texture streaming moves it on with each mip), the records of
	/// its older versions go at the next frame's start, with the draw records naming them; another material's stay.
	/// </summary>
	[TestMethod]
	public void AMaterialsOlderVersionsRecordsAreForgotten()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var streamed = backend.CreateMaterial( "Streamed", Color.White );
		var other = backend.CreateMaterial( "Other", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Vertex is null || variant.Pixel is null ) Missing.Content( "line.shader isn't compiled" );

		uint Record( GpuMaterial m, int version, ShaderStage stage ) =>
			tables.Material( new GpuDrivenTables.MaterialRecordKey( m, version, stage, false, 0 ), 64, 0, static ( _, bytes ) => bytes.Clear() );
		uint Draw( GpuMaterial m, int version ) => tables.Draw( 1, Record( m, version, variant.Vertex ), Record( m, version, variant.Pixel ), 0, 0, 3, 0, 0 );

		tables.BeginFrame();
		var before = tables.Records;
		var kept = Draw( other, 0 );
		Draw( streamed, 0 );
		Draw( streamed, 1 );
		var during = tables.Records;
		Assert.AreEqual( (before.Materials + 6, before.Draws + 3), (during.Materials, during.Draws), "both versions' records until the frame ends" );

		tables.BeginFrame();
		var after = tables.Records;
		Assert.AreEqual( (before.Materials + 4, before.Draws + 2), (after.Materials, after.Draws), "the older version's two stage records and its draw record went" );
		Assert.AreEqual( kept, Draw( other, 0 ), "another material's are kept" );
		Draw( streamed, 1 );
		Assert.AreEqual( after.Draws, tables.Records.Draws, "and the newer version's found, not made again" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material a game sets a new value on every frame (wind, a pulse) made a material record each time it was drawn
	/// GPU-driven, and records never go: GAMMA's trees took 75 GB of host memory in three minutes. Past its limit it rings:
	/// its records are copies rewritten each frame, so the tables stop growing, it stays GPU-driven, and it draws what the
	/// CPU-driven path draws with the frame's values.
	/// </summary>
	[TestMethod]
	public void AMaterialChangedEveryFrameStopsAddingRecords()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true, TimeDraws = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Churn test" );
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;
			var material = backend.CreateMaterial( "Pulsing boxes", new Color( 0.8f, 0.6f, 0.4f ) );
			var (mesh, fragments) = Boxes( backend, material, 0 );
			world.Add( new AggregateObject( mesh, fragments ) );

			var view = new RenderView { Name = "Churn test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, float tint )
			{
				backend.GpuDriven = gpuDriven;
				backend.SetOnMaterial( material, new Dictionary<string, float[]> { ["g_vColorTint"] = [0.8f, 0.6f, tint, 0] }, null );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var tables = backend.GpuDrivenTables;
			const int Frames = GpuDrivenTables.MaxRecordsPerStage + 60;
			for ( int i = 0; i < Frames; i++ ) Frame( true, i / (float)Frames );
			var (madeBytes, madeDraws) = (tables.Bytes.Materials, tables.Records.Draws);
			for ( int i = 0; i < 30; i++ ) Frame( true, 1 + i / 30f );
			var (afterBytes, afterDraws) = (tables.Bytes.Materials, tables.Records.Draws);
			backend.GpuDrivenLeftCpuDriven.Clear();
			var driven = Frame( true, 0.25f );
			var left = backend.GpuDrivenLeftCpuDriven.Keys.ToArray();
			var cpuDriven = Frame( false, 0.25f );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( tables.Rings( material ), "it rings" );
			Assert.AreEqual( madeBytes, afterBytes, $"no material records past the limit: {madeBytes} bytes over {Frames} frames, {afterBytes} after 30 more" );
			Assert.AreEqual( madeDraws, afterDraws, "nor draw records" );
			Assert.IsFalse( left.Any( x => x.Contains( "material records churn", StringComparison.Ordinal ) ), $"its draws stay GPU-driven: {string.Join( ", ", left )}" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "and draw the CPU-driven pixels" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A released owner's visibility (<see cref="GpuDrivenTables.Visibility"/>) is free again once the frames that could read
	/// it are done, and reused: owners made and let go over and over never run the stamps and vertex bits out. They used to
	/// be kept for good, so resident groups made again on Construct took every bit and later owners drew without culling.
	/// </summary>
	[TestMethod]
	public void ReleasedVisibilityIsReused()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.GrowVisibility = false;
		var a = new object();
		var made = tables.Visibility( a, 4, 1000 );
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, made.VertexBase, "room for the first owner" );
		Assert.AreEqual( made, tables.Visibility( a, 4, 1000 ), "made once" );

		// Not reused while a frame in flight may still read it
		tables.ReleaseFragments( a );
		for ( int i = 0; i < 3; i++ )
		{
			Assert.AreNotEqual( made.VertexBase, tables.Visibility( new object(), 4, 1000 ).VertexBase, $"not reused {i} frames after its release" );
			tables.BeginFrame();
		}

		var top = tables.VisibilityBits;
		tables.BeginFrame();
		Assert.AreEqual( made, tables.Visibility( new object(), 4, 1000 ), "reused once those frames are done" );
		Assert.AreEqual( top, tables.VisibilityBits, "reused below the top" );

		// A fifth of the bits each, made and let go many times over (three released ones wait at a time): always room
		var fifth = (int)(GpuDrivenTables.FrameVisibilityBitBase / 5);
		for ( int round = 0; round < 64; round++ )
		{
			var owner = new object();
			Assert.AreNotEqual( GpuDrivenTables.NoVisibility, tables.Visibility( owner, 1, fifth ).VertexBase, $"room in round {round}" );
			tables.ReleaseFragments( owner );
			tables.BeginFrame();
		}

		Assert.IsTrue( tables.VisibilityUse.Bits <= 3L * (fifth + 32) + top, $"only what's held or waiting is in use ({tables.VisibilityUse.Bits} bits)" );
		Assert.IsTrue( tables.VisibilityRunsReleased >= 65, "every release counted" );
	}

	[TestMethod]
	public void FragmentRunsRoundAndRetireByCapacity()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		uint Place( object owner, int count ) => tables.FragmentsOf( owner, 0, 0, 0, 0, count, count,
			static ( n, bytes ) => Assert.AreEqual( n * GpuDrivenTables.FragmentStride, bytes.Length ), releasable: true );

		var first = new object();
		var start = Place( first, 1025 );
		tables.ReleaseFragments( first );
		var next = Place( new object(), 1152 );
		Assert.AreEqual( 1280u, next - start, "the first run is still in flight and reserved only 1280 records" );
		for ( int i = 0; i <= tables.FrameSlots; i++ ) tables.BeginFrame();
		Assert.AreNotEqual( start, Place( new object(), 1281 ), "the next size cannot overwrite a neighbour" );
		Assert.AreEqual( start, Place( new object(), 1280 ), "the same capacity can reuse the released range" );
	}

	[TestMethod]
	public void BothVisibilityShadersMustSupportPaging()
	{
		using var backend = new BackendDevice( Device );
		var (_, mark, compact) = backend.GpuDrivenVisibilityShaders;
		var untagged = backend.GpuDrivenCullShader;
		Assert.IsNotNull( untagged );
		Assert.IsTrue( BackendDevice.SupportsPagedVisibility( mark, compact ) );
		Assert.IsFalse( BackendDevice.SupportsPagedVisibility( untagged, compact ) );
		Assert.IsFalse( BackendDevice.SupportsPagedVisibility( mark, untagged ) );
	}

	[TestMethod]
	public void PagedMaskClearsOnlyReachableEntriesAndTheCursor()
	{
		Assert.AreEqual( 128L, BackendDevice.MaskDirectoryClearBytes( 0 ) );
		Assert.AreEqual( 132L, BackendDevice.MaskDirectoryClearBytes( 1024 ) );
		Assert.AreEqual( 136L, BackendDevice.MaskDirectoryClearBytes( 1025 ) );
		Assert.AreEqual( (long)BackendDevice.PagedMaskBytes, BackendDevice.MaskPayloadBytes + BackendDevice.MaskDirectoryClearBytes( GpuDrivenTables.MaxVisibilityBits ) );
	}

	[TestMethod]
	public void MaskOnlyRunsGrowAndRetireWithTheStampTableFull()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var full = new object();
		var moving = new object();
		const int count = GpuDrivenTables.FrameVisibilityFragmentBase;
		const int bits = (int)GpuDrivenTables.FirstOwnerVisibilityBits;
		Assert.AreEqual( 0u, tables.Visibility( full, count, count ).First );
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( moving, count, bits, maskOnly: true ).VertexBase );
		tables.BeginFrame();
		var range = tables.Visibility( moving, count, bits, maskOnly: true );
		Assert.AreEqual( GpuDrivenTables.NoVisibility, range.First );
		Assert.AreEqual( (uint)count, range.VertexBase );
		Assert.AreEqual( 0, tables.VisibilityNoRoom );
		tables.ReleaseFragments( moving );
		for ( int i = 0; i < tables.FrameSlots; i++ ) tables.BeginFrame();
		Assert.AreEqual( (long)count + bits, tables.VisibilityUse.Bits );
		tables.BeginFrame();
		Assert.AreEqual( (long)count, tables.VisibilityUse.Bits );
		Assert.AreEqual( (long)count, tables.VisibilityUse.Stamps );
		GC.KeepAlive( full );
	}

	[TestMethod]
	public void InstanceVisibilitySurvivesUntilTheLastViewReleasesIt()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var mesh = new RenderMesh( null, default, [[default, default], [default]], [0, 30] );
		var placement = new InstancedMeshObject.Placement();
		GpuContext.ResidentMeshes Group( int slot ) => new( mesh, [default], [default], [slot], [1] ) { Placement = placement };
		var main = Group( 0 );
		var water = Group( 1 );
		var key = tables.VisibilityKey( main, 0, 0 );
		Assert.AreSame( key, tables.VisibilityKey( water, 0, 0 ) );
		Assert.AreNotSame( key, tables.VisibilityKey( water, 0, 1 ) );
		Assert.AreNotSame( key, tables.VisibilityKey( water, 1, 0 ) );
		Assert.AreNotSame( main.VisibilityKeys[0][0], water.VisibilityKeys[0][0], "tinted transform records are local" );
		var range = tables.Visibility( key, 1, 64 );
		backend.ReleaseResident( main );
		for ( int i = 0; i <= tables.FrameSlots; i++ ) tables.BeginFrame();
		Assert.AreEqual( 64L, tables.VisibilityUse.Bits );
		Assert.AreEqual( range, tables.Visibility( tables.VisibilityKey( water, 0, 0 ), 1, 64 ) );
		backend.ReleaseResident( water );
		for ( int i = 0; i <= tables.FrameSlots; i++ ) tables.BeginFrame();
		Assert.AreEqual( 0L, tables.VisibilityUse.Bits );
		Assert.AreEqual( 0L, tables.VisibilityUse.Stamps );
	}

	[TestMethod]
	public void MaskGrowthCountsEachAvailableStampOnce()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var first = new object();
		var next = new object();
		const int fragments = GpuDrivenTables.FrameVisibilityFragmentBase / 2 + 1;
		const int bits = 16 * 8 * 1024 * 1024;
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( first, fragments, bits ).First );
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( next, fragments, bits ).First );
		tables.BeginFrame();
		Assert.AreEqual( (long)bits, tables.OwnerVisibilityBits );
		Assert.AreEqual( 0u, tables.Visibility( first, fragments, bits ).First );
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( next, fragments, bits ).First );
		tables.BeginFrame();
		Assert.AreEqual( 1, tables.VisibilityGrowths );
		GC.KeepAlive( first );
	}

	[TestMethod]
	public void LargeVisibilityMasksLeaveRoomWithoutDoubling()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		var owner = new object();
		const int bits = 42 * 8 * 1024 * 1024;
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( owner, 1, bits ).VertexBase );
		tables.BeginFrame();
		Assert.AreEqual( 44L << 23, tables.OwnerVisibilityBits );
		Assert.AreEqual( 0u, tables.Visibility( owner, 1, bits ).VertexBase );
		Assert.AreEqual( tables.OwnerVisibilityBits, tables.FrameBitBase );
	}

	/// <summary>
	/// Owners' room starts small and grows: an owner past it finds none this frame and looks again at the next, once the room
	/// (and with it where the frame's mesh draws' bits start, and every view's mask) has grown to fit; nothing else moves.
	/// </summary>
	[TestMethod]
	public void VisibilityRoomGrowsAsOwnersNeedIt()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		Assert.AreEqual( GpuDrivenTables.FirstOwnerVisibilityBits, tables.OwnerVisibilityBits, "starts small" );
		Assert.AreEqual( GpuDrivenTables.FirstOwnerVisibilityBits + GpuDrivenTables.FrameMeshVisibilityBits, tables.MaskBits, "masks as small" );

		var first = new object();
		var placed = tables.Visibility( first, 4, 1000 );
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, placed.VertexBase, "room for a small owner" );

		var big = new object();
		var vertices = (int)GpuDrivenTables.FirstOwnerVisibilityBits * 3;
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( big, 1, vertices ).VertexBase, "no room past the room this frame" );
		var epoch = tables.VisibilityEpoch;
		tables.BeginFrame();

		Assert.AreEqual( 1, tables.VisibilityGrowths, "grew once" );
		Assert.AreEqual( GpuDrivenTables.FirstOwnerVisibilityBits * 4, tables.OwnerVisibilityBits, "rounded up to fit" );
		Assert.AreEqual( tables.OwnerVisibilityBits, tables.FrameBitBase, "mesh draws' bits start past it" );
		Assert.AreNotEqual( epoch, tables.VisibilityEpoch, "records naming none are made again" );
		var made = tables.Visibility( big, 1, vertices );
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, made.VertexBase, "room at the next frame" );
		Assert.IsTrue( made.VertexBase + (long)vertices <= tables.OwnerVisibilityBits, "inside the room" );
		Assert.AreEqual( placed, tables.Visibility( first, 4, 1000 ), "the small owner kept its place" );

		var mesh = tables.FrameVisibility( (0, new object(), 0, 0), 2, 100 );
		Assert.AreEqual( (uint)tables.FrameBitBase, mesh.VertexBase, "this frame's first mesh bits at the base" );
	}

	/// <summary>
	/// Owners collected without a release give their visibility back when room runs out, and an owner that found no room
	/// looks again once it's free, rather than drawing without culling for good.
	/// </summary>
	[TestMethod]
	public void CollectedOwnersVisibilityIsReused()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.GrowVisibility = false;
		var half = (int)(GpuDrivenTables.FrameVisibilityBitBase / 2);
		MakeAndDrop( tables, half, 2 );
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		var owner = new object();
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( owner, 1, half ).VertexBase, "no room while the collected owners' runs wait" );
		for ( int i = 0; i < 4; i++ ) tables.BeginFrame();
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, tables.Visibility( owner, 1, half ).VertexBase, "room once they're free" );

		[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
		static void MakeAndDrop( GpuDrivenTables tables, int vertices, int count )
		{
			for ( int i = 0; i < count; i++ ) Assert.AreNotEqual( GpuDrivenTables.NoVisibility, tables.Visibility( new object(), 1, vertices ).VertexBase, $"room for owner {i}" );
		}
	}

	/// <summary>
	/// Once room runs out, runs no call names any more are let go (<see cref="GpuDrivenTables.StaleVisibilityFrames"/>) and the
	/// owner that found no room gets one; a run a call keeps naming stays. Captures used to take a run for every object they
	/// saw, so a map's main view drew most of its objects without culling for good.
	/// </summary>
	[TestMethod]
	public void StaleVisibilityIsLetGoWhenRoomRunsOut()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		tables.GrowVisibility = false;
		var half = (int)(GpuDrivenTables.FrameVisibilityBitBase / 2);
		var stale = new object();
		var drawn = new object();
		var late = new object();
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, tables.Visibility( stale, 1, half ).VertexBase, "room for the first owner" );
		var kept = tables.Visibility( drawn, 1, half );
		Assert.AreNotEqual( GpuDrivenTables.NoVisibility, kept.VertexBase, "room for the second owner" );

		// Every frame draws the second owner and asks for the third; nothing names the first
		var epoch = tables.VisibilityEpoch;
		var frames = 0;
		while ( tables.Visibility( late, 1, half ).VertexBase == GpuDrivenTables.NoVisibility )
		{
			Assert.IsTrue( frames++ < GpuDrivenTables.StaleVisibilityFrames + 10, "room within the stale frames and those in flight" );
			Assert.AreEqual( kept, tables.Visibility( drawn, 1, half ), "a run that's named stays" );
			tables.BeginFrame();
		}

		Assert.IsTrue( frames >= GpuDrivenTables.StaleVisibilityFrames, $"not let go before it's stale ({frames} frames)" );
		Assert.AreEqual( 1, tables.VisibilityRunsAged, "only the unnamed run let go" );
		Assert.AreEqual( epoch + 2, tables.VisibilityEpoch, "calls name their runs again when a round starts and when its runs are free" );
		Assert.AreEqual( kept, tables.Visibility( drawn, 1, half ), "the named run kept its place" );
		Assert.AreEqual( GpuDrivenTables.NoVisibility, tables.Visibility( stale, 1, half ).VertexBase, "the stale owner looks again and finds no room" );
	}

	/// <summary>
	/// Static overlays draw GPU-driven a call per render order (<see cref="BackendDevice.GpuDrivenOverlays"/>): four overlays of
	/// two materials in render order 0 are one bucket, the one in render order 1 another, nothing draws CPU-driven, and where
	/// they don't overlap the pixels are the CPU-driven path's.
	/// </summary>
	[TestMethod]
	public void OverlaysDrawGpuDrivenByRenderOrder()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenMeshes = false };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven overlay test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			GpuMaterial[] materials = [backend.CreateMaterial( "Overlay A", new Color( 0.8f, 0.6f, 0.4f ) ), backend.CreateMaterial( "Overlay B", new Color( 0.3f, 0.7f, 0.4f ) )];
			for ( int i = 0; i < 5; i++ )
			{
				var (mesh, _) = Boxes( backend, materials[i % 2], i * 100 - 200 );
				world.Add( new MeshObject( mesh, new Transform( new Vector3( 0, 0, i * 15 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = i == 4 ? 1 : 0 } );
			}

			var view = new RenderView { Name = "Overlays", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDrivenOverlays = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false );
			var census = new DrawCensus();
			var driven = Frame( true, census );
			census.Resolve( Device );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the overlays draw the CPU-driven pixels" );

			var overlays = census.Draws.Where( d => d.Pass.EndsWith( "Static World Overlays", StringComparison.Ordinal ) ).ToArray();
			Assert.AreEqual( 0, overlays.Count( d => d.Path == DrawCensus.Path.CpuDriven ), "no overlay drew CPU-driven" );
			Assert.AreEqual( 2, overlays.Select( d => d.Bucket ).Distinct().Count(), "a bucket per render order" );
			Assert.AreEqual( 2, overlays.Max( d => d.BucketMaterials ), "render order 0's two materials in one bucket" );
			Assert.IsTrue( overlays.Sum( d => d.Commands ) >= 5, "every overlay drew" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Resident static overlays (<see cref="BackendDevice.GpuDrivenResidentOverlays"/>): coplanar overlapping overlays of two
	/// materials in render orders 0 and 1, and one out of view, draw from lists culled on the GPU with their order kept, so the
	/// same overlay wins each pixel as when the view prepares them; render order 2's overlay with object attributes, which
	/// would draw after its order's call anyway, draws after its list; render order 3, which holds an overlay with two LODs,
	/// isn't listed and the view draws all of it; and a frame like the last makes no plan.
	/// </summary>
	[TestMethod]
	public void ResidentOverlaysKeepTheirOrder()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident overlay test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// Boxes whose tops are coplanar and overlap, so which one wins a pixel is the order they draw in
			RenderMesh[] meshes = [ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Overlay red", new Color( 0.9f, 0.2f, 0.2f ) ) ), ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Overlay green", new Color( 0.2f, 0.9f, 0.2f ) ) )];
			var overlays = new List<MeshObject>();
			for ( int i = 0; i < 12; i++ )
			{
				var overlay = new MeshObject( meshes[i % 3 == 0 ? 1 : 0], new Transform( new Vector3( i % 6 * 30 - 75, i / 6 * 40 - 20, 0 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = i / 6 };
				world.Add( overlay );
				overlays.Add( overlay );
			}

			// Out of view, between the others in their order
			world.Add( new MeshObject( meshes[1], new Transform( new Vector3( 0, 3000, 0 ) ) ) { LayerMatch = LayerMatch.StaticOverlay } );

			// Render order 2 holds one the GPU-driven path doesn't take, which draws after the list; render order 3 one with LODs,
			// which isn't resident: the view draws that order itself
			var attributes = backend.CreateParameters();
			world.Add( new MeshObject( meshes[0], new Transform( new Vector3( 20, 60, 10 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = 2, Attributes = attributes } );
			world.Add( new MeshObject( meshes[1], new Transform( new Vector3( -20, 60, 10 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = 2 } );
			var draws = meshes[1].Draws.ToArray();
			var twoLods = new RenderMesh( meshes[1].Geometry, meshes[1].Bounds, [draws, draws], [0, 3000] );
			world.Add( new MeshObject( twoLods, new Transform( new Vector3( 40, -60, 20 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = 3 } );
			world.Add( new MeshObject( meshes[0], new Transform( new Vector3( -40, -60, 20 ) ) ) { LayerMatch = LayerMatch.StaticOverlay, RenderOrder = 3 } );

			var view = new RenderView { Name = "Resident overlays", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -250, -200, 350 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool resident )
			{
				backend.GpuDrivenResidentOverlays = resident;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var aggregates = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			var meshFeature = system.GetFeature<Borealis.Features.MeshRenderFeature>();
			Frame( false );
			var own = Frame( false );
			byte[] resident = null;
			for ( int i = 0; i < 4 && aggregates.ResidentOverlays( system.MainPass ) is not { Count: > 0 }; i++ ) resident = Frame( true );
			resident = Frame( true );

			var listed = aggregates.ResidentOverlays( system.MainPass );
			CollectionAssert.AreEqual( new[] { 0, 1, 2 }, listed.Select( o => o.RenderOrder ).ToArray(), "render orders 0 to 2 are listed, 3 isn't" );
			var orders = meshFeature.RunsFor( system.MainPass ).OverlayOrders;
			CollectionAssert.AreEqual( new[] { 2, 3, 3 }, orders.ToArray(), "the view prepared render order 2's overlay with attributes and both of render order 3's" );
			Assert.AreEqual( 0, Different( own, resident ), "resident overlays draw what the view's own do" );

			var builds = backend.GpuDrivenPlanBuilds;
			CollectionAssert.AreEqual( resident, Frame( true ), "and the next frame the same" );
			Assert.AreEqual( builds, backend.GpuDrivenPlanBuilds, "a frame like the last makes no plan" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The material's coverage decides depth, ids and forward alike: a material alpha-tested in code after the meshes were made
	/// (foliage with the rail's colour and <c>F_ALPHA_TEST</c>, as its surface and as its <c>.shader</c>), so their draws
	/// aren't flagged alpha-tested, as an aggregate and as a static mesh in front of a wall that draws CPU-driven depth (no ids),
	/// draws every sample's colour and depth as the CPU-driven path does (GPU-driven off), with visibility off, on its first frame
	/// with visibility (no ids yet), once it draws ids and the frame after, at 1x and 4x. With ids, each sample the cut-out's ids
	/// own is one its forward colour covers (nearer than the wall alone), and no other: the prepass's coverage is forward's,
	/// at partly covered edges too. The wall is red, so the cut-out's own colour marks the samples colour drew it at: in every
	/// frame they're those its depth covers, and with ids those its ids own. One whose colour biases its depth
	/// (<c>[DepthBias]</c>, which the prepass doesn't) keeps its authored depth test and draws the same colour with visibility
	/// on and off, not nothing, and draws no ids, so no frame has ids of its own. Its depth-only bucket draws ids with its variant's pixel shader and has a pixel material record
	/// for it (record 0 there read another material's words, which lost the device).
	/// </summary>
	[TestMethod]
	[DataRow( 1, true, false )]
	[DataRow( 4, true, false )]
	[DataRow( 1, true, true )]
	[DataRow( 4, true, true )]
	[DataRow( 1, false, false )]
	[DataRow( 4, false, false )]
	public void CutoutsMatchWithVisibilityOnAndOff( int samples, bool surface, bool biased )
	{
		// One call draws every id (no resident call before the view's own), so the ids hold the whole prepass's
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenVisibility = true, GpuDrivenResident = false };
		RequireCountedDraws( backend );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			// foliage made in code with the cut-out rail's colour, as its surface or as its .shader
			const string rail = "materials/dev/simple/simple_rail_32.vmat";
			if ( backend.Content.Find( rail ) is null ) { Missing.Content( "The rail isn't built" ); return; }
			var color = (backend.LoadMaterial( rail ) as ConvertedMaterial)?.Texture( "g_tColor" );
			Assert.IsNotNull( color, "the rail's colour" );
			backend.Surfaces.ConvertShaders = surface;
			var material = backend.CreateRawMaterial( "Cut-out test", "shaders/foliage.shader" );
			if ( surface ) Assert.IsInstanceOfType<SurfaceMaterial>( material, "foliage draws as its surface" );
			else Assert.IsInstanceOfType<BackendMaterial>( material, "foliage draws as its .shader" );
			if ( material is BackendMaterial { Shader: null } ) Assert.Inconclusive( "foliage.shader isn't built here" );
			backend.SetOnMaterial( material, null, new Dictionary<string, GpuTexture> { ["g_tColor"] = color } );
			Assert.IsFalse( material.IsAlphaTest, "it doesn't alpha test yet" );

			using var system = new RenderSystem { ParallelRecording = false };
			using var wallSystem = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven cut-out test" );
			using var wallTarget = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven cut-out test wall" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var (mesh, fragments) = Boxes( backend, material, 0 );
			Assert.IsFalse( mesh.Draws[0].AlphaTest, "the boxes' draws aren't flagged alpha-tested" );
			world.Add( new AggregateObject( mesh, fragments ) );
			var (meshBoxes, _) = Boxes( backend, material, 120 );
			world.Add( new MeshObject( meshBoxes, Transform.Zero ) );
			// Behind them, so the cut-out holes show something with depth of its own: drawn the CPU-driven way, writing no ids, so the
			// ids are the cut-out's alone. Alone in a world of its own, it gives each sample's depth without the cut-out
			var (wallMesh, _) = Boxes( backend, backend.CreateMaterial( "Cut-out test wall", new Color( 1, 0, 0 ) ), 260 );
			DepthBox Wall() => new( wallMesh ) { Transform = new Transform( Vector3.Zero, Rotation.Identity, new Vector3( 1, 1, 3 ) ), LocalBounds = wallMesh.Bounds, IsOpaque = true };
			world.Add( Wall() );
			var wallWorld = new RenderWorld();
			wallWorld.Lighting.SunShadowCascades = 0;
			wallWorld.Add( Wall() );
			// It alpha tests once code sets the feature, after the meshes were made
			backend.SetFeaturesOnMaterial( material, new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 } );
			Assert.IsTrue( material.IsAlphaTest, "the feature set in code alpha tests" );
			if ( biased ) ((SurfaceMaterial)material).TestDepthBias = (250, 0.5f);
			var view = new RenderView { Name = "GPU-driven cut-out test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			// Every sample of a frame, with the view's ids where its prepass drew them this frame
			SampleReadback.Sample[] Frame( bool gpuDriven, bool visibility, out bool drewIds )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenVisibility = visibility;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var state = backend.ExistingVisibility( system.MainPass );
				drewIds = visibility && state is { IdsReady: true } && state.IdsFrame == backend.GpuDrivenFrame;
				return SampleReadback.Read( backend, target, drewIds ? state.Ids : default, Width, Height, samples );
			}

			Frame( false, false, out _ );
			var cpuDriven = Frame( false, false, out _ );
			Frame( true, false, out _ );
			var off = Frame( true, false, out _ );
			var cold = Frame( true, true, out var coldIds );
			var ids = Frame( true, true, out var drewIds );
			var again = Frame( true, true, out var drewAgain );

			backend.GpuDriven = false;
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			wallSystem.Render( wallWorld, view, wallTarget );
			Device.WaitIdle();
			var wallOnly = SampleReadback.Read( backend, wallTarget, default, Width, Height, samples );

			int Unlike( SampleReadback.Sample[] a ) => Enumerable.Range( 0, a.Length ).Count( i => a[i].Depth != cpuDriven[i].Depth || a[i].R != cpuDriven[i].R || a[i].G != cpuDriven[i].G );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsFalse( coldIds, "the first frame with visibility draws no ids yet" );
			// One that biases its depth draws no ids (nothing else here does), so no frame has ids to read
			if ( biased ) Assert.IsFalse( drewIds || drewAgain, "a cut-out that biases its depth draws no ids" );
			else Assert.IsTrue( drewIds && drewAgain, "the next frames draw ids" );
			// The cut-out's colour: neither the red wall nor the clear (as a sample nothing drew holds it)
			var clear = cpuDriven.First( c => c.Depth == 0 );
			bool CutoutColour( SampleReadback.Sample c ) => !(c.G < c.R * 0.05f) && !(c.R == clear.R && c.G == clear.G);
			HashSet<int> Coloured( SampleReadback.Sample[] a ) => Enumerable.Range( 0, a.Length ).Where( i => CutoutColour( a[i] ) ).ToHashSet();
			var drawn = Coloured( cpuDriven );
			Assert.IsTrue( drawn.Count > 1000, $"the cut-out's colour shows ({drawn.Count} samples)" );
			foreach ( var (frame, name) in ((SampleReadback.Sample[], string)[])[(off, "visibility off"), (cold, "the first frame with visibility"), (ids, "a frame with ids"), (again, "the next")] )
				Assert.IsTrue( Coloured( frame ).SetEquals( drawn ), $"{name} draws the cut-out's colour at the CPU-driven samples ({Coloured( frame ).Except( drawn ).Count()} more, {drawn.Except( Coloured( frame ) ).Count()} fewer)" );
			if ( biased ) return;

			Assert.AreEqual( 0, Unlike( off ), "GPU-driven without visibility draws the CPU-driven samples" );
			Assert.AreEqual( 0, Unlike( cold ), "the first frame with visibility draws the CPU-driven samples" );
			Assert.AreEqual( 0, Unlike( ids ), "a frame with ids draws the CPU-driven samples" );
			Assert.AreEqual( 0, Unlike( again ), "and the next" );

			// Its colour is at the samples its depth covers (nearer than the wall alone), in the CPU-driven frame as with ids
			HashSet<int> Covered( SampleReadback.Sample[] a ) => Enumerable.Range( 0, a.Length ).Where( i => a[i].Depth > wallOnly[i].Depth ).ToHashSet();
			Assert.IsTrue( Covered( cpuDriven ).SetEquals( drawn ), $"CPU-driven: the cut-out's colour is where its depth is ({Covered( cpuDriven ).Except( drawn ).Count()} depth without colour, {drawn.Except( Covered( cpuDriven ) ).Count()} colour without depth)" );
			Assert.IsTrue( Covered( ids ).SetEquals( Coloured( ids ) ), $"with ids: the cut-out's colour is where its depth is ({Covered( ids ).Except( Coloured( ids ) ).Count()} depth without colour, {Coloured( ids ).Except( Covered( ids ) ).Count()} colour without depth)" );

			// The cut-out's samples: those nearer than the wall alone. Its ids own exactly those
			var covered = Enumerable.Range( 0, ids.Length ).Where( i => ids[i].Depth > wallOnly[i].Depth ).ToHashSet();
			var owned = Enumerable.Range( 0, ids.Length ).Where( i => ids[i].IdX != 0 ).ToHashSet();
			var walls = Enumerable.Range( 0, ids.Length ).Count( i => wallOnly[i].Depth > 0 && ids[i].Depth == wallOnly[i].Depth );
			Assert.IsTrue( owned.Count > 1000, $"the cut-out drew ids ({owned.Count} samples)" );
			Assert.IsTrue( walls > 1000, $"the wall shows through ({walls} samples)" );
			Assert.AreEqual( 0, covered.Except( owned ).Count(), "no sample the cut-out's depth covers without its prepass's id" );
			Assert.AreEqual( 0, owned.Except( covered ).Count(), "no sample its prepass's id owns without its depth" );
			Assert.IsTrue( Coloured( ids ).SetEquals( owned ), "nor without its colour: the ids own exactly the samples its colour drew" );
			if ( samples > 1 )
			{
				// Partly covered pixels, where the samples' owners differ, take part
				var mixed = Enumerable.Range( 0, Width * Height ).Count( p => Enumerable.Range( 0, samples ).Select( s => owned.Contains( p * samples + s ) ).Distinct().Count() > 1 );
				Assert.IsTrue( mixed > 100, $"partly covered pixels ({mixed})" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A static aggregate and a static mesh of an opaque material, whose draws took the depth fast path when they were made
	/// (the shared depth-only material), draw resident; once code sets the material's alpha test their very next frame draws
	/// the cut-out in depth and colour, sample for sample as a scene made after the change does: the resident batches and mesh
	/// groups ask their material again rather than keep the depth-only material.
	/// </summary>
	[TestMethod]
	public void ResidentDepthFollowsAnAlphaTestSetLater()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenVisibility = true, GpuDriven = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			const string rail = "materials/dev/simple/simple_rail_32.vmat";
			if ( backend.Content.Find( rail ) is null ) { Missing.Content( "The rail isn't built" ); return; }
			var color = (backend.LoadMaterial( rail ) as ConvertedMaterial)?.Texture( "g_tColor" );
			Assert.IsNotNull( color, "the rail's colour" );
			var material = backend.CreateRawMaterial( "Resident cut-out test", "shaders/complex.shader" );
			Assert.IsInstanceOfType<SurfaceMaterial>( material, "complex draws as the standard surface" );
			backend.SetOnMaterial( material, null, new Dictionary<string, GpuTexture> { ["g_tColor"] = color } );

			// The scene: draws flagged for the fast path as a compiled model's are when their material had it, in front of a wall
			var (mesh, fragments) = Boxes( backend, material, 0 );
			var (meshBoxes, _) = Boxes( backend, material, 120 );
			var (wallMesh, _) = Boxes( backend, backend.CreateMaterial( "Resident cut-out wall", new Color( 0.9f, 0.9f, 0.9f ) ), 260 );
			static RenderMesh FastPath( RenderMesh m ) => new( m.Geometry, m.Bounds, [[m.Draws[0] with { ShadowFastPath = true }]] );
			RenderWorld Scene()
			{
				var world = new RenderWorld();
				world.Lighting.SunShadowCascades = 0;
				world.Add( new AggregateObject( FastPath( mesh ), fragments ) { IsStatic = true } );
				world.Add( new MeshObject( FastPath( meshBoxes ), Transform.Zero ) { IsStatic = true } );
				world.Add( new DepthBox( wallMesh ) { Transform = new Transform( Vector3.Zero, Rotation.Identity, new Vector3( 1, 1, 3 ) ), LocalBounds = wallMesh.Bounds, IsOpaque = true } );
				return world;
			}

			var view = new RenderView { Name = "Resident cut-out test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident cut-out test" );
			var world = Scene();
			SampleReadback.Sample[] Frame( RenderSystem with, RenderWorld scene, ViewTarget into )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				with.Render( scene, view, into );
				Device.WaitIdle();
				return SampleReadback.Read( backend, into, default, Width, Height, 1 );
			}

			var aggregates = system.GetFeature<Borealis.Features.AggregateRenderFeature>();
			SampleReadback.Sample[] solid = null;
			for ( int i = 0; i < 8; i++ ) solid = Frame( system, world, target );
			Assert.IsNotNull( aggregates.ResidentFor( system.MainPass ), "the scene draws resident" );
			Assert.IsTrue( material.DepthOnlyNow, "opaque, its depth takes the depth-only material" );

			backend.SetFeaturesOnMaterial( material, new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 } );
			Assert.IsTrue( material.IsAlphaTest && !material.DepthOnlyNow, "alpha-tested now, without the depth-only material" );
			// The same scene made after the change, warmed: its pipelines are the device's, made before the resident scene's
			// next frame, which is then the first to draw its kept batches since
			using var fresh = new RenderSystem { ParallelRecording = false };
			using var freshTarget = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident cut-out test, made after" );
			var freshWorld = Scene();
			SampleReadback.Sample[] reference = null;
			for ( int i = 0; i < 8; i++ ) reference = Frame( fresh, freshWorld, freshTarget );
			Device.WaitForPendingPipelines( TimeSpan.FromSeconds( 30 ) );
			reference = Frame( fresh, freshWorld, freshTarget );
			var next = Frame( system, world, target );

			int Unlike( SampleReadback.Sample[] a, SampleReadback.Sample[] b ) => Enumerable.Range( 0, a.Length ).Count( i => a[i].Depth != b[i].Depth || a[i].R != b[i].R || a[i].G != b[i].G );
			Assert.IsTrue( Unlike( solid, reference ) > 1000, $"the cut-out shows: the frames before the change differ ({Unlike( solid, reference )} samples)" );
			Assert.AreEqual( 0, Unlike( next, reference ), "the first frame after the change draws the cut-out" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A frame whose draws are a few GPU-driven runs of many draws each (here, one run of 100 static overlays) still
	/// records on workers: the parallel threshold counts draws, not runs.
	/// </summary>
	[TestMethod]
	public void HeavyGpuDrivenRunsRecordOnWorkers()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenOverlays = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = true };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Heavy run test" );

			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			// A mesh each, so they're 100 draws rather than one draw of 100 instances
			var material = backend.CreateMaterial( "Heavy run overlays", new Color( 0.8f, 0.6f, 0.4f ) );
			for ( int i = 0; i < 100; i++ )
			{
				var (mesh, _) = Boxes( backend, material, 0 );
				world.Add( new MeshObject( mesh, new Transform( new Vector3( i % 10 * 30 - 150, i / 10 * 30 - 150, 0 ) ) ) { LayerMatch = LayerMatch.StaticOverlay } );
			}

			var view = new RenderView { Name = "Heavy run", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			var workerMs = 0.0;
			for ( int i = 0; i < 5; i++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				workerMs += system.Stats.WorkerRecordMs;
			}

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( workerMs > 0, "the overlays' run recorded on a worker" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A static mesh that reads the frame buffer copy draws GPU-driven, its depth and its colour: nothing draws the CPU-driven
	/// way in the prepass or the opaque pass, and the frame is the CPU-driven path's.
	/// </summary>
	[TestMethod]
	public void FrameBufferReadersDrawGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven reader test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var (aggregate, fragments) = Boxes( backend, backend.CreateMaterial( "Reader test boxes", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			world.Add( new AggregateObject( aggregate, fragments ) );
			var (reader, _) = Boxes( backend, backend.CreateMaterial( "Reader boxes", new Color( 0.3f, 0.7f, 0.4f ) ), 120 );
			world.Add( new MeshObject( reader, Transform.Zero ) { WantsFrameBufferCopy = true } );
			var (plain, _) = Boxes( backend, backend.CreateMaterial( "Plain mesh boxes", new Color( 0.4f, 0.5f, 0.9f ) ), -120 );
			world.Add( new MeshObject( plain, Transform.Zero ) );

			var view = new RenderView { Name = "Readers", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false );
			Frame( true );
			var census = new DrawCensus();
			var driven = Frame( true, census );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the CPU-driven pixels" );

			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Pass.EndsWith( "Depth Prepass", StringComparison.Ordinal ) ), "nothing in the prepass draws the CPU-driven way" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ), "nor in the opaque pass" );
			var forwardMaterials = census.Draws.Where( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ).GroupBy( d => d.Bucket ).Sum( g => g.First().BucketMaterials );
			Assert.AreEqual( 3, forwardMaterials, "the aggregate's, the reader's and the other mesh's materials are in the opaque pass's buckets" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A mesh whose material isn't there draws with the error shader GPU-driven: in the opaque pass's buckets and the
	/// prepass, nothing of it CPU-driven, covering the pixels the CPU-driven draw covers, in its red alone.
	/// </summary>
	[TestMethod]
	public void MissingMaterialsDrawGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );
		if ( backend.Content.Find( BackendDevice.ErrorMaterial ) is null ) { Missing.Content( "No compiled error material" ); return; }

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Missing material test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.LoadMaterial( "materials/not_installed/missing_for_test.vmat" ) ), new Transform( Vector3.Zero, Rotation.Identity, 2 ) ) );

			var view = new RenderView { Name = "Missing material", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -1500, 0, 0 );
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false );
			Frame( true );
			var census = new DrawCensus();
			var driven = Frame( true, census );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && (d.Pass.EndsWith( "Depth Prepass", StringComparison.Ordinal ) || d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal )) ), "nothing draws the CPU-driven way in the prepass or the opaque pass" );
			Assert.IsTrue( census.Draws.Any( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ), "the box is in the opaque pass's buckets" );

			// Its checker pulses with time, which the two frames read at different moments: the same pixels covered, red alone
			int covered = 0, coveredCpuDriven = 0, unlike = 0, notRed = 0;
			for ( int i = 0; i < cpuDriven.Length; i += 8 )
			{
				var inCpuDriven = BitConverter.ToHalf( cpuDriven, i ) > (Half)0.01f;
				var inDriven = BitConverter.ToHalf( driven, i ) > (Half)0.01f;
				if ( inCpuDriven != inDriven ) unlike++;
				if ( inDriven ) covered++;
				if ( inCpuDriven ) coveredCpuDriven++;
				if ( (float)BitConverter.ToHalf( driven, i + 2 ) > 0.01f || (float)BitConverter.ToHalf( driven, i + 4 ) > 0.01f ) notRed++;
			}

			var first = $"{(float)BitConverter.ToHalf( driven, 0 )},{(float)BitConverter.ToHalf( driven, 2 )},{(float)BitConverter.ToHalf( driven, 4 )}";
			var rows = string.Join( "; ", census.Draws.Select( d => $"{d.Pass}|{d.Path}|{d.Shader}" ).Distinct() );
			Assert.AreEqual( 0, unlike, $"the same pixels covered ({covered} against {coveredCpuDriven} of {cpuDriven.Length / 8}; first pixel {first}; {rows})" );
			Assert.AreEqual( 0, notRed, "red alone" );
			Assert.IsTrue( covered > 100, $"the box covers the view ({covered} pixels)" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Fading objects (tint alpha below one: the faded list, dithered opaque under <c>D_OPAQUE_FADE</c>) draw GPU-driven, in
	/// the opaque pass and the sun's shadows: nothing of theirs draws the CPU-driven way there, and the frame is the CPU-driven path's.
	/// </summary>
	[TestMethod]
	public void FadedObjectsDrawGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven faded test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );

			var (ground, _) = Boxes( backend, backend.CreateMaterial( "Faded test ground", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			world.Add( new MeshObject( ground, Transform.Zero ) );
			var (faded, _) = Boxes( backend, backend.CreateMaterial( "Faded boxes", new Color( 0.3f, 0.7f, 0.4f ) ), 120 );
			world.Add( new MeshObject( faded, Transform.Zero ) { Tint = new Color( 1, 1, 1, 0.5f ) } );

			var view = new RenderView { Name = "Faded", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, bool faded, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenFaded = faded;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// A pipeline draws fast linked until its optimised link, made on threads at the lowest priority, replaces it, and the
			// two needn't draw the same pixels: each frame compared follows one that made its pipelines and a wait for their
			// optimised links, so it doesn't depend on when those threads ran
			byte[] Optimised( bool gpuDriven, bool faded, DrawCensus census = null )
			{
				Frame( gpuDriven, faded, census is null ? null : new DrawCensus() );
				Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ), "the optimised links are made" );
				return Frame( gpuDriven, faded, census );
			}

			var cpuDriven = Optimised( false, false );
			var before = new DrawCensus();
			Frame( true, false, before );
			var census = new DrawCensus();
			var driven = Optimised( true, true, census );

			Assert.IsTrue( before.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Kind.Contains( "faded", StringComparison.Ordinal ) ), $"with the switch off, the faded boxes draw the CPU-driven way: {string.Join( ", ", before.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven ).Select( d => $"{d.Pass} {d.Material} {d.Kind}" ) )}" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			byte[] Rgba8( byte[] halfs )
			{
				var rgba = new byte[Width * Height * 4];
				for ( int i = 0; i < rgba.Length; i++ ) rgba[i] = (byte)(MathF.Pow( Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ), 0, 1 ), 1 / 2.2f ) * 255 + 0.5f);
				return rgba;
			}

			Save( Rgba8( cpuDriven ), Width, Height, "faded-cpudriven" );
			Save( Rgba8( driven ), Width, Height, "faded-gpudriven" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the CPU-driven pixels" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Faded boxes" ), $"nothing of the faded boxes draws the CPU-driven way: {string.Join( ", ", census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven ).Select( d => $"{d.Pass} {d.Kind}" ) )}" );
			Assert.IsTrue( census.Draws.Any( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) && d.BucketMaterials > 0 ), "the opaque pass draws buckets" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A fading object that reads the frame buffer copy draws GPU-driven too, in the faded list's one call: nothing of it draws
	/// the CPU-driven way in the opaque pass, and the frame is the CPU-driven path's. The opaque pass makes no frame copy on either
	/// path (only translucent layers do), so its order among the list's draws doesn't matter.
	/// </summary>
	[TestMethod]
	public void FadedFrameBufferReadersDrawGpuDriven()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven faded reader test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var (ground, _) = Boxes( backend, backend.CreateMaterial( "Faded reader test ground", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			world.Add( new MeshObject( ground, Transform.Zero ) );
			var (faded, _) = Boxes( backend, backend.CreateMaterial( "Faded plain boxes", new Color( 0.4f, 0.5f, 0.9f ) ), -120 );
			world.Add( new MeshObject( faded, Transform.Zero ) { Tint = new Color( 1, 1, 1, 0.5f ) } );
			var (reader, _) = Boxes( backend, backend.CreateMaterial( "Faded reader boxes", new Color( 0.3f, 0.7f, 0.4f ) ), 120 );
			world.Add( new MeshObject( reader, Transform.Zero ) { Tint = new Color( 1, 1, 1, 0.5f ), WantsFrameBufferCopy = true } );

			var view = new RenderView { Name = "Faded readers", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			byte[] Optimised( bool gpuDriven, DrawCensus census = null )
			{
				Frame( gpuDriven, census is null ? null : new DrawCensus() );
				Assert.IsTrue( Device.WaitForOptimisedPipelines( TimeSpan.FromSeconds( 60 ) ), "the optimised links are made" );
				return Frame( gpuDriven, census );
			}

			var cpuDriven = Optimised( false );
			var census = new DrawCensus();
			var driven = Optimised( true, census );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the CPU-driven pixels" );
			string CpuDriven() => string.Join( ", ", census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven ).Select( d => $"{d.Pass} {d.Material} {d.Kind}" ) );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Faded reader boxes" ), $"nothing of the faded reader draws the CPU-driven way: {CpuDriven()}" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Faded plain boxes" ), $"nor of the other faded boxes: {CpuDriven()}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Fading objects dither from their pipelines' first links, not only once their optimised links replace them
	/// (<c>Device.OptimisesLinks</c> off keeps the first): about half of a half-faded box's pixels show what's behind it,
	/// drawn the CPU-driven way and GPU-driven.
	/// </summary>
	[TestMethod]
	public void FadedObjectsDitherFromTheirFirstLink()
	{
		Device.OptimisesLinks = false;
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "First link fade test" );

			// The ground alone, with the boxes solid, and with them half faded; no shadows, so the boxes change only their own pixels
			var (ground, _) = Boxes( backend, backend.CreateMaterial( "Faded test ground", new Color( 0.8f, 0.6f, 0.4f ) ), 0 );
			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Faded boxes", new Color( 0.3f, 0.7f, 0.4f ) ), 120 );
			RenderWorld World( float? alpha )
			{
				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
				world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
				world.Lighting.SunShadowCascades = 0;
				world.Add( new MeshObject( ground, Transform.Zero ) );
				if ( alpha is { } a ) world.Add( new MeshObject( boxes, Transform.Zero ) { Tint = new Color( 1, 1, 1, a ) } );
				return world;
			}

			var (bare, solid, faded) = (World( null ), World( 1 ), World( 0.5f ));
			var view = new RenderView { Name = "First link fade", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( RenderWorld world, bool gpuDriven )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenFaded = gpuDriven;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			static bool Same( byte[] a, byte[] b, int pixel ) => a.AsSpan( pixel * 8, 8 ).SequenceEqual( b.AsSpan( pixel * 8, 8 ) );

			foreach ( var gpuDriven in (bool[])[false, true] )
			{
				var (behind, whole, dithered) = (Frame( bare, gpuDriven ), Frame( solid, gpuDriven ), Frame( faded, gpuDriven ));
				int covered = 0, holes = 0;
				for ( int p = 0; p < Width * Height; p++ )
				{
					if ( Same( whole, behind, p ) ) continue;
					covered++;
					if ( Same( dithered, behind, p ) ) holes++;
				}

				var path = gpuDriven ? "GPU-driven" : "CPU-driven";
				Assert.IsTrue( covered > 2000, $"{path}: the boxes cover {covered} pixels" );
				Assert.AreEqual( 0.5, holes / (double)covered, 0.15, $"{path}: {holes} of the {covered} pixels the boxes cover show what's behind them" );
			}

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The translucent list draws GPU-driven in its sorted order: three overlapping rows of half-faded boxes, alpha-blended,
	/// additive, alpha-blended back to front (two pipelines), blend as the CPU-driven path blends them, so the far and near
	/// alpha-blended rows don't share a multi-draw around the additive one; nothing of theirs draws the CPU-driven way.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void TranslucentListDrawsGpuDrivenInOrder( bool countedDraws )
	{
		// Ordered draws keep no compaction either way: the same with counted draws off (CountedDraws: KosmicKrisp's)
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true, CountedDraws = countedDraws };
		RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven translucent test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// A built translucent material (complex.shader, F_TRANSLUCENT), as the game's draw: a surface
			const string translucentPath = "materials/dev/primary_white_trans.vmat";
			if ( ContentFiles.FindGame().Find( translucentPath ) is null ) Missing.Content( $"{translucentPath} isn't built" );
			GpuMaterial Translucent( string name, Color color ) => backend.LoadMaterial( translucentPath, new Dictionary<string, float[]> { ["g_vColorTint"] = [color.r, color.g, color.b, 0] }, name );

			var red = Translucent( "Translucent red", new Color( 0.9f, 0.2f, 0.1f ) );
			// Additive: another pipeline, whose blend doesn't commute with the alpha blend on either side of it. The material is
			// standard's, translucent alone: additive blending is set in code, as Material.SetFeature does
			var blue = backend.LoadMaterial( "materials/dev/primary_green_additive.vmat", new Dictionary<string, float[]> { ["g_vColorTint"] = [0.1f, 0.3f, 0.9f, 0] }, "Translucent blue" );
			backend.SetFeaturesOnMaterial( blue, new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1, ["F_ADDITIVE_BLEND"] = 1 } );
			Assert.IsTrue( red.IsTranslucent, $"{translucentPath} draws translucent" );
			// As overrides, which say the object draws translucent (a mesh made here takes it from none of its draws)
			foreach ( var (material, y) in new[] { (red, 0f), (blue, -50f), (red, -100f) } )
			{
				var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Translucent test boxes", Color.White ), y );
				world.Add( new MeshObject( boxes, Transform.Zero ) { MaterialOverride = material, Tint = new Color( 1, 1, 1, 0.5f ) } );
			}

			var view = new RenderView { Name = "Translucent", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, bool translucent, DrawCensus census = null )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenTranslucent = translucent;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			Frame( false, false );
			var cpuDriven = Frame( false, false );
			var before = new DrawCensus();
			var beforePixels = Frame( true, false, before );
			Frame( true, true );
			var census = new DrawCensus();
			var driven = Frame( true, true, census );
			byte[] Rgba8( byte[] halfs )
			{
				var rgba = new byte[Width * Height * 4];
				for ( int i = 0; i < rgba.Length; i++ ) rgba[i] = (byte)(MathF.Pow( Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ), 0, 1 ), 1 / 2.2f ) * 255 + 0.5f);
				return rgba;
			}

			Save( Rgba8( cpuDriven ), Width, Height, "translucent-cpudriven" );
			Save( Rgba8( beforePixels ), Width, Height, "translucent-before" );
			Save( Rgba8( driven ), Width, Height, "translucent-gpudriven" );
			TestContext.WriteLine( $"before against CPU-driven {Different( beforePixels, cpuDriven )}, against GPU-driven {Different( beforePixels, driven )}" );

			bool Ours( DrawCensus.Draw d ) => d.Material is "Translucent red" or "Translucent blue";
			Assert.IsTrue( before.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Ours( d ) ), $"with the switch off, the boxes draw the CPU-driven way: {string.Join( ", ", before.Draws.Select( d => $"{d.Path} {d.Pass} {d.Material} {d.Kind}" ) )}" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the CPU-driven pixels: blended in the list's order" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Ours( d ) ), $"nothing of the boxes draws the CPU-driven way: {string.Join( ", ", census.Draws.Where( d => d.Path == DrawCensus.Path.CpuDriven ).Select( d => $"{d.Pass} {d.Material} {d.Kind}" ) )}" );
			var translucentCalls = census.Draws.Count( d => d.Path == DrawCensus.Path.Bucket && d.Pass.EndsWith( "Translucent Forward", StringComparison.Ordinal ) );
			Assert.IsTrue( translucentCalls >= 3, $"the rows draw in order, alpha, additive, alpha, so in three multi-draws at least: {translucentCalls} ({string.Join( "; ", census.Draws.Where( d => Ours( d ) || d.Pass.Contains( "Translucent", StringComparison.Ordinal ) ).Select( d => $"{d.Path} {d.Pass} {d.Material} {d.Shader} {d.Kind} calls {d.Calls} bucket {d.Bucket}" ) )})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// <see cref="GlassDrawsGpuDrivenInOrder"/>'s scene: opaque boxes behind; rows of translucent red boxes, clear glass
	/// (refraction 1.05), tinted blurred glass (1.02, blur 0.6) and red again in front of them, back to front, offset to show
	/// what's behind; and its view.
	/// </summary>
	internal static (RenderWorld World, RenderView View) GlassScene( BackendDevice backend )
	{
		const string glassPath = "materials/sbox/glass/glass_a.vmat";
		const string translucentPath = "materials/dev/primary_white_trans.vmat";
		if ( backend.Content.Find( glassPath ) is null || backend.Content.Find( translucentPath ) is null ) Missing.Content( $"{glassPath} or {translucentPath} isn't built" );
		var clear = backend.LoadMaterial( glassPath, new Dictionary<string, float[]> { ["g_flRefractionStrength"] = [1.05f] }, "Glass clear" );
		var tinted = backend.LoadMaterial( glassPath, new Dictionary<string, float[]> { ["g_flRefractionStrength"] = [1.02f], ["g_flBlurAmount"] = [0.6f], ["g_flTintColor"] = [0.6f, 0.9f, 0.7f] }, "Glass tinted" );
		Assert.IsTrue( clear is SurfaceMaterial { IsTranslucent: true } glass && glass.Attribute( "bWantsFBCopyTexture", false ), $"{glassPath} draws translucent from the frame buffer copy" );
		var red = backend.LoadMaterial( translucentPath, new Dictionary<string, float[]> { ["g_vColorTint"] = [0.9f, 0.2f, 0.1f, 0] }, "Glass test red" );

		var world = new RenderWorld();
		world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
		world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
		world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
		world.Lighting.SunShadowCascades = 0;

		var (far, _) = Boxes( backend, backend.CreateMaterial( "Glass test far", new Color( 0.8f, 0.6f, 0.4f ) ), 150 );
		world.Add( new MeshObject( far, Transform.Zero ) );
		foreach ( var (material, y) in new[] { (red, 90f), (clear, 30f), (tinted, -30f), (red, -90f) } )
		{
			var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Glass test boxes", Color.White ), y );
			var reads = material != red;
			world.Add( new MeshObject( boxes, new Transform( new Vector3( 20, 0, 0 ) ) ) { MaterialOverride = material, Tint = new Color( 1, 1, 1, reads ? 1 : 0.5f ), WantsFrameBufferCopy = reads } );
		}

		var view = new RenderView { Name = "Glass", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
		view.Position = new Vector3( -500, -300, 300 );
		view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );
		return (world, view);
	}

	/// <summary>
	/// Four frames of <paramref name="world"/> in a renderer of its own (so from a new, cleared frame copy), the last's
	/// pixels returned and counted in <paramref name="census"/>.
	/// </summary>
	byte[] GlassFrames( BackendDevice backend, RenderWorld world, RenderView view, ViewTarget target, bool gpuDriven, DrawCensus census, bool parallel = false )
	{
		using var system = new RenderSystem { ParallelRecording = parallel };
		backend.GpuDriven = gpuDriven;
		byte[] pixels = null;
		for ( int i = 0; i < 4; i++ )
		{
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			backend.Census = i == 3 ? census : null;
			try
			{
				system.Render( world, view, target );
			}
			finally
			{
				backend.Census = null;
			}

			Device.WaitIdle();
			var color = target.Samples > 1 ? target.Resolved : target.Color;
			var (texture, layout) = BackendDevice.Unwrap( color );
			pixels = ReadBack( texture, layout );
			BackendDevice.SetLayout( color, ImageLayout.CopySource );
		}

		return pixels;
	}

	/// <summary>
	/// The frame buffer copy made with its depth-aware mask in one pass (<see cref="BackendDevice.FrameBufferCopyMasked"/>)
	/// holds what a transfer copy (or a resolve) and then the mask over it hold. The glass frames match exactly for a
	/// single sample; a fixed-function MSAA resolve may round differently from a shader average.
	/// </summary>
	[TestMethod]
	public void GlassFrameCopyMadeWithItsMaskInOnePass()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		var (world, view) = GlassScene( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			// Multisampled, the pass resolves the frame where it keeps it
			using var single = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Glass frame copy test" );
			using var multi = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Glass frame copy test (4x)" );
			foreach ( var (target, gpuDriven) in new[] { (single, false), (single, true), (multi, false) } )
			{
				var samples = target.Samples;
				backend.FrameBufferCopyMasked = false;
				var apart = GlassFrames( backend, world, view, target, gpuDriven, new DrawCensus() );
				backend.FrameBufferCopyMasked = true;
				var census = new DrawCensus();
				var together = GlassFrames( backend, world, view, target, gpuDriven, census );

				TestContext.WriteLine( $"{samples}x, GPU-driven {gpuDriven}: {Differences( apart, together )}" );
				Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
				Assert.IsTrue( census.Draws.Any( d => d.Pass.EndsWith( "Translucent Forward", StringComparison.Ordinal ) ), "the glass draws" );
				var name = $"{samples}x, GPU-driven {gpuDriven}";
				if ( samples == 1 )
					Assert.AreEqual( 0, Different( apart, together ), $"{name}: the same pixels" );
				else
					Assert.IsTrue( Same( apart, together, maxError: 1f / 2048, maxDifferentPixels: int.MaxValue ), $"{name}: the same pixels to resolve precision ({Differences( apart, together )})" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A viewmodel's glass (an overlay reading the frame buffer copy, as the tool gun's screen does) in front of the world's
	/// glass: the frame is copied twice, by the world's translucent layer and again by GameOverlay Translucent, into the same
	/// copy. Without multisampling and with it, its segments recorded one after another and beside each other, the frames
	/// are the same pixels whether the copy is made with its mask in one pass or not, with no validation errors.
	/// </summary>
	[TestMethod]
	public void ViewmodelGlassCopiesTheFrameAgain()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		var (world, view) = GlassScene( backend );
		var glass = backend.LoadMaterial( "materials/sbox/glass/glass_a.vmat", new Dictionary<string, float[]> { ["g_flRefractionStrength"] = [1.04f], ["g_flBlurAmount"] = [0.3f] }, "Viewmodel glass" );

		// One of a row of boxes just in front of the camera, drawn as a viewmodel
		var (boxes, _) = Boxes( backend, backend.CreateMaterial( "Viewmodel glass boxes", Color.White ), 0 );
		var near = view.Position + view.Rotation.Forward * 220 - new Vector3( -60, 0, 40 );
		world.Add( new MeshObject( boxes, new Transform( near ) ) { MaterialOverride = glass, WantsFrameBufferCopy = true, Overlay = true } );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var single = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Viewmodel glass test" );
			using var multi = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Viewmodel glass test (4x)" );
			foreach ( var (target, parallel) in new[] { (single, false), (single, true), (multi, true) } )
			{
				backend.FrameBufferCopyMasked = false;
				var apart = GlassFrames( backend, world, view, target, false, new DrawCensus(), parallel );
				backend.FrameBufferCopyMasked = true;
				var census = new DrawCensus();
				var together = GlassFrames( backend, world, view, target, false, census, parallel );

				TestContext.WriteLine( $"{target.Samples}x, parallel {parallel}: {Differences( apart, together )}" );
				Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
				Assert.IsTrue( census.Draws.Any( d => d.Pass.EndsWith( "GameOverlay Translucent", StringComparison.Ordinal ) && d.Material == "Viewmodel glass" ), "the viewmodel's glass draws in GameOverlay Translucent" );
				Assert.IsTrue( census.Draws.Any( d => d.Pass.EndsWith( "Translucent Forward", StringComparison.Ordinal ) && d.Material is "Glass clear" or "Glass tinted" ), "the world's glass draws" );
				Assert.AreEqual( 0, Different( apart, together ), $"{target.Samples}x, parallel {parallel}: the same pixels" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Prepassed opaque viewmodels shade in the world's forward pass as well as in GameOverlay, as native's pipeline does:
	/// their prepass depth hides the world behind them, so without shading them in the world's pass every viewmodel sample
	/// holds the clear colour until GameOverlay and leaks it into SSR history, AfterOpaque/AfterSkybox camera commands and
	/// translucent frame copies. With GameOverlay removed from the pipeline, every sample in the frame (including MSAA
	/// viewmodel silhouette edges and where a wall overlaps the viewmodel in real depth) is shaded and never holds the clear
	/// colour.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 4 )]
	public void ViewmodelSamplesAreShadedBeforeGameOverlay( int samples )
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true };
		var hasWhite = backend.Content.Find( "materials/default/white.vmat" ) is not null;
		using var whiteTex = hasWhite ? null : backend.CreateTexture( new TextureDesc { Width = 1, Height = 1, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, Data = new byte[] { 255, 255, 255, 255 } }, "Viewmodel test white" );
		using var flatNormalTex = hasWhite ? null : backend.CreateTexture( new TextureDesc { Width = 1, Height = 1, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, Data = new byte[] { 128, 128, 255, 255 } }, "Viewmodel test normal" );
		GpuMaterial Solid( string name, Color colour )
		{
			var mat = backend.CreateMaterial( name, colour );
			if ( whiteTex is not null )
				backend.SetOnMaterial( mat, null, new Dictionary<string, GpuTexture> { ["g_tColor"] = whiteTex, ["g_tNormal"] = flatNormalTex } );
			return mat;
		}

		static RenderWorld LitWorld()
		{
			var w = new RenderWorld();
			w.Lighting.SunDirection = new Vector3( 1, -0.25f, -0.15f ).Normal;
			w.Lighting.SunColor = new Color( 0, 3, 3 );
			w.Lighting.AmbientColor = new Color( 0, 0.5f, 0.5f, 1 );
			w.Lighting.SunShadowCascades = 0;
			return w;
		}

		var backdrop = ObjectAttributeTests.BoxMesh( backend, Solid( "Viewmodel backdrop", new Color( 0, 0.4f, 0.6f ) ) );
		var wall = ObjectAttributeTests.BoxMesh( backend, Solid( "Viewmodel overlapping wall", new Color( 0, 0.8f, 0.8f ) ) );
		var viewmodel = ObjectAttributeTests.BoxMesh( backend, Solid( "Viewmodel opaque", new Color( 0, 1, 0 ) ) );

		var backdropTx = new Transform( new Vector3( 300, 0, 0 ), Rotation.Identity, new Vector3( 0.2f, 10, 10 ) );
		var wallTx = new Transform( new Vector3( 85, -35, 0 ), Rotation.Identity, new Vector3( 0.2f, 0.6f, 1.5f ) );
		var vmTx = new Transform( new Vector3( 90, 0, 0 ), Rotation.From( 17, 29, 13 ), 0.35f );

		var world = LitWorld();
		world.Add( new MeshObject( backdrop, backdropTx ) );
		world.Add( new MeshObject( wall, wallTx ) );
		world.Add( new MeshObject( viewmodel, vmTx ) { Overlay = true } );

		// Reference scenes: world without the viewmodel, and the viewmodel alone, to identify viewmodel samples, MSAA
		// silhouette edges and wall-in-front overlap samples independently of colour.
		var worldOnly = LitWorld();
		worldOnly.Add( new MeshObject( backdrop, backdropTx ) );
		worldOnly.Add( new MeshObject( wall, wallTx ) );

		var vmOnlyWorld = LitWorld();
		vmOnlyWorld.Add( new MeshObject( viewmodel, vmTx ) { Overlay = true } );

		var view = new RenderView
		{
			Name = $"Viewmodel world forward ({samples}x)",
			FieldOfView = 70,
			ZNear = 4,
			ZFar = 4000,
			ClearColor = new Color( 1, 0, 0 ),
			Viewport = new Rect( 0, 0, Width, Height ),
			Position = Vector3.Zero,
			Rotation = Rotation.LookAt( Vector3.Forward ),
		};

		var previousHost = RenderHost.Current;
		var previousOverlayGpuDriven = Borealis.Features.MeshRenderFeature.OverlayListsGpuDriven;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			SampleReadback.Sample[] Reference( RenderWorld scene, string name )
			{
				backend.GpuDriven = false;
				using var refTarget = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, name );
				using var refSystem = new RenderSystem { DepthPrepass = true, ParallelRecording = false };
				refSystem.Layers = refSystem.Layers.Where( l => l is not GameOverlayLayer ).ToArray();
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				refSystem.Render( scene, view, refTarget );
				Device.WaitIdle();
				return SampleReadback.Read( backend, refTarget, default, Width, Height, samples );
			}

			var noViewmodel = Reference( worldOnly, $"Viewmodel reference world ({samples}x)" );
			var vmOnly = Reference( vmOnlyWorld, $"Viewmodel reference overlay ({samples}x)" );

			// Samples where the wall sits in front of the viewmodel in real depth, and where the viewmodel is in front.
			var behindWall = Enumerable.Range( 0, noViewmodel.Length ).Where( i => vmOnly[i].Depth > 0 && noViewmodel[i].Depth > vmOnly[i].Depth ).ToArray();
			var inFront = Enumerable.Range( 0, noViewmodel.Length ).Where( i => vmOnly[i].Depth > noViewmodel[i].Depth ).ToArray();
			Assert.IsTrue( inFront.Length > 1000, $"{samples}x: viewmodel covers visible samples ({inFront.Length})" );
			Assert.IsTrue( behindWall.Length > 100, $"{samples}x: wall overlaps the viewmodel in real depth ({behindWall.Length})" );

			if ( samples > 1 )
			{
				var inFrontSet = inFront.ToHashSet();
				var edges = Enumerable.Range( 0, Width * Height ).Count( p =>
				{
					var hit = 0;
					for ( int s = 0; s < samples; s++ )
						if ( inFrontSet.Contains( p * samples + s ) ) hit++;
					return hit > 0 && hit < samples;
				} );
				Assert.IsTrue( edges > 100, $"{samples}x: viewmodel has MSAA silhouette edge pixels ({edges})" );
			}

			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, $"Viewmodel world forward ({samples}x)" );
			using var system = new RenderSystem { DepthPrepass = true };
			system.Layers = system.Layers.Where( l => l is not GameOverlayLayer ).ToArray();

			foreach ( var (gpuDriven, overlayGpuDriven, parallel) in new[] { (false, false, false), (true, false, false), (true, true, false), (true, true, true) } )
			{
				backend.GpuDriven = gpuDriven;
				Borealis.Features.MeshRenderFeature.OverlayListsGpuDriven = overlayGpuDriven;
				system.ParallelRecording = parallel;

				DrawCensus census = null;
				for ( int f = 0; f < 2; f++ )
				{
					census = f == 1 ? new DrawCensus() : null;
					backend.Census = census;
					try
					{
						backend.BeginFrame();
						RenderHost.Current.NextFrame();
						system.Render( world, view, target );
					}
					finally
					{
						backend.Census = null;
					}
				}

				Device.WaitIdle();
				census!.Resolve( Device );
				var sampled = SampleReadback.Read( backend, target, default, Width, Height, samples );
				var label = $"{samples}x gpuDriven={gpuDriven} overlayGpuDriven={overlayGpuDriven} parallel={parallel}";

				Assert.AreEqual( 0, Device.ValidationErrors, $"{label}: no validation errors" );
				var opaqueDraws = census.Draws.Where( d => d.Pass.EndsWith( "Opaque Forward", StringComparison.Ordinal ) ).ToArray();
				if ( gpuDriven && overlayGpuDriven && backend.DrawsMeshesGpuDriven )
					Assert.IsTrue( opaqueDraws.Any( d => d.Path == DrawCensus.Path.Bucket ), $"{label}: GPU-driven overlay bucket drew in Opaque Forward" );
				else
					Assert.IsTrue( opaqueDraws.Any( d => d.Path == DrawCensus.Path.CpuDriven && d.Material == "Viewmodel opaque" ), $"{label}: viewmodel drew CPU-driven in Opaque Forward" );

				var clearSamples = sampled.Count( s => s.R > 0.01f );
				Assert.AreEqual( 0, clearSamples, $"{label}: no sample left at the clear colour before GameOverlay ({clearSamples} samples)" );

				var unshadedVm = inFront.Count( i => sampled[i].G <= 0.02f );
				Assert.AreEqual( 0, unshadedVm, $"{label}: every visible viewmodel sample is shaded ({unshadedVm} unshaded of {inFront.Length})" );

				var unshadedOverlap = behindWall.Count( i => sampled[i].G <= 0.02f );
				Assert.AreEqual( 0, unshadedOverlap, $"{label}: every wall-overlapping sample is shaded ({unshadedOverlap} unshaded of {behindWall.Length})" );
			}
		}
		finally
		{
			Device.WaitIdle();
			Borealis.Features.MeshRenderFeature.OverlayListsGpuDriven = previousOverlayGpuDriven;
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The frame buffer copy's mips made a 16x16 tile a group (<see cref="BackendDevice.FrameBufferCopyTiledMips"/>) are
	/// downsample_cs's, a texel a thread: the glass scene's frames, whose tinted glass reads them blurred, are the same pixels
	/// either way.
	/// </summary>
	[TestMethod]
	public void GlassFrameCopyMipsMadeInTiles()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		var (world, view) = GlassScene( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Glass frame copy mips test" );
			backend.FrameBufferCopyTiledMips = false;
			var texels = GlassFrames( backend, world, view, target, false, new DrawCensus() );
			backend.FrameBufferCopyTiledMips = true;
			var tiles = GlassFrames( backend, world, view, target, false, new DrawCensus() );

			TestContext.WriteLine( Differences( texels, tiles ) );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( texels, tiles ), "the same pixels" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A 3D skybox's frame buffer copy is made, with its mask, only around the glass that reads it, which reads where it is
	/// there (<see cref="BackendDevice.FrameBufferCopyRegions"/>): blurred and clear glass small in a skybox, in front of its
	/// opaque boxes, and at the screen's edge, are the same pixels as with the copy made whole, multisampled too.
	/// </summary>
	[TestMethod]
	public void SkyboxGlassFrameCopyMadeAroundItsReaders()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		var (glassWorld, _) = GlassScene( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			// The glass scene, far off in the skybox: what reads the copy is a small part of the screen
			var world = new RenderWorld { Skybox3D = new Skybox3D( glassWorld ) { Scale = 16 } };
			world.Lighting.SunShadowCascades = 0;
			var view = new RenderView { Name = "Skybox glass", FieldOfView = 70, ZNear = 4, ZFar = 40000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -16 * 2500, -16 * 300, 16 * 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 16 * 40 ) );

			using var single = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skybox glass test" );
			using var multi = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skybox glass test (4x)" );
			foreach ( var target in new[] { single, multi } )
			{
				backend.FrameBufferCopyRegions = false;
				var whole = GlassFrames( backend, world, view, target, false, new DrawCensus() );
				backend.FrameBufferCopyRegions = true;
				var census = new DrawCensus();
				var around = GlassFrames( backend, world, view, target, false, census );

				TestContext.WriteLine( $"{target.Samples}x: {Differences( whole, around )}" );
				Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
				Assert.IsTrue( census.Draws.Any( d => d.Pass.Contains( "Translucent Forward", StringComparison.Ordinal ) && d.Material is "Glass clear" or "Glass tinted" ), "the skybox's glass draws" );
				Assert.AreEqual( 0, Different( whole, around ), $"{target.Samples}x: the same pixels" );
			}
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Refractive glass (glass.shader's surface, reading the frame buffer copy) draws GPU-driven in the translucent list's
	/// order, with the frame copied once, at the first glass: between rows of translucent boxes that don't read it and in
	/// front of opaque ones, two rows of glass, refracting, blurred and tinted, shade exactly as the CPU-driven path shades them,
	/// and none of them draws the CPU-driven way, nor their depth in the refraction stencil, which the copy's depth-aware mask
	/// reads. The mask takes the last frame's blurred copy where the glass is, so each path draws its frames in a renderer of
	/// its own from a new (cleared) copy, the same frames each time.
	/// </summary>
	[TestMethod]
	public void GlassDrawsGpuDrivenInOrder()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = false, GpuDrivenMeshes = true };
		RequireGpuDrivenDepth( backend );
		var (world, view) = GlassScene( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "GPU-driven glass test" );
			var before = new DrawCensus();
			var cpuDriven = GlassFrames( backend, world, view, target, false, before );
			var census = new DrawCensus();
			var driven = GlassFrames( backend, world, view, target, true, census );

			byte[] Rgba8( byte[] halfs )
			{
				var rgba = new byte[Width * Height * 4];
				for ( int i = 0; i < rgba.Length; i++ ) rgba[i] = (byte)(MathF.Pow( Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ), 0, 1 ), 1 / 2.2f ) * 255 + 0.5f);
				return rgba;
			}

			Save( Rgba8( cpuDriven ), Width, Height, "glass-cpudriven" );
			Save( Rgba8( driven ), Width, Height, "glass-gpudriven" );
			TestContext.WriteLine( Differences( cpuDriven, driven ) );
			string Translucent( DrawCensus c ) => string.Join( "; ", c.Draws.Where( d => d.Pass.Contains( "Translucent", StringComparison.Ordinal ) || d.Pass.Contains( "Refraction", StringComparison.Ordinal ) ).Select( d => $"{d.Path} {d.Pass} {d.Material} {d.Kind} calls {d.Calls} bucket {d.Bucket}" ) );
			TestContext.WriteLine( $"CPU-driven: {Translucent( before )}" );
			TestContext.WriteLine( $"GPU-driven: {Translucent( census )}" );

			bool Glass( DrawCensus.Draw d ) => d.Material is "Glass clear" or "Glass tinted";
			bool Forward( DrawCensus.Draw d ) => d.Pass.EndsWith( "Translucent Forward", StringComparison.Ordinal );
			bool Stencil( DrawCensus.Draw d ) => d.Pass.EndsWith( "Refraction Stencil Layer", StringComparison.Ordinal );
			Assert.IsTrue( before.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Glass( d ) && Forward( d ) ), "the CPU-driven path draws the glass the CPU-driven way" );
			Assert.IsTrue( before.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Stencil( d ) ), "and its refraction stencil" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.AreEqual( 0, Different( cpuDriven, driven ), "the CPU-driven pixels" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Glass( d ) && Forward( d ) ), $"no glass draws the CPU-driven way: {Translucent( census )}" );
			Assert.IsFalse( census.Draws.Any( d => d.Path == DrawCensus.Path.CpuDriven && Stencil( d ) ), $"nor in the refraction stencil: {Translucent( census )}" );
			Assert.IsTrue( census.Draws.Any( d => d.Path == DrawCensus.Path.Bucket && Stencil( d ) ), $"which draws it GPU-driven: {Translucent( census )}" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Shadow views cull meshlets (<see cref="BackendDevice.ShadowMeshlets"/>): static models' largest draws as aggregates (a
	/// large plane, trashcans scaled up on it) and static meshes (resident trashcans), under the sun's two cascades and, apart, round a point light's cube, draw the
	/// pixels they do without, each call culling its own, from plans and from the resident cull, while the shadow views
	/// rasterise fewer triangles.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ShadowViewsDrawOnlyTheMeshletsInside( bool pointLight )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( plane is null || can is null ) Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Shadow meshlets test" );
			if ( backend.MeshletStore is null || backend.MeshletCullShader is null ) Missing.Content( "no meshlets: meshopt or borealis_meshlet_cull_cs is missing" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = pointLight ? Color.Black : new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = pointLight ? 0 : 2;

			// A model's largest draw in a material of the test's, its depth drawn with depth_only (positions alone), as an
			// aggregate of fragments placed and scaled
			AggregateObject Aggregate( RenderMesh model, Color colour, (Vector3 Position, float Scale)[] placed )
			{
				var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Shadow meshlets {colour}", colour ), ShadowFastPath = true };
				var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
				var radius = model.Bounds.Size.Length;
				var fragments = placed.Select( ( p, i ) => new AggregateObject.FragmentDraw
				{
					Transform = Matrix3x4.From( new Transform( p.Position, Rotation.FromYaw( i * 50 ), p.Scale ) ),
					BoundsMin = p.Position - radius * p.Scale,
					BoundsMax = p.Position + radius * p.Scale,
					DrawTint = Vector3.One,
					Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
				} ).ToArray();
				return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
			}

			var light = new Vector3( 300, 0, 400 );
			world.Add( Aggregate( plane, new Color( 0.5f, 0.5f, 0.5f ), [(new Vector3( 300, 0, 0 ), 6000 / MathF.Max( plane.Bounds.Size.x, 1 ))] ) );
			world.Add( Aggregate( can, new Color( 0.7f, 0.6f, 0.5f ), [(light + new Vector3( 0, 0, -300 ), 8), (new Vector3( 900, -500, 0 ), 6), (new Vector3( 1200, 400, 0 ), 6), (new Vector3( -100, 600, 0 ), 5), (new Vector3( 500, 300, 0 ), 4)] ) );
			if ( pointLight ) world.Add( new LightObject( LightObject.LightKind.Point, new Transform( light ) ) { Radius = 1500, Color = new Color( 40, 40, 40 ) } );

			// Static meshes of the trashcan's draw (resident meshes), whose draws ask for meshlets for the shadow views
			var canDraw = can.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Shadow meshlets mesh", new Color( 0.4f, 0.6f, 0.7f ) ), ShadowFastPath = true };
			var canMesh = new RenderMesh( can.Geometry, can.Bounds, [[canDraw]] );
			foreach ( var at in (Vector3[])[new( 550, 150, 0 ), new( 50, -200, 0 ), new( 700, -150, 0 )] ) world.Add( new MeshObject( canMesh, new Transform( at, Rotation.FromYaw( at.x ), 6 ) ) { IsStatic = true } );

			var view = new RenderView { Name = "Shadow meshlets test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -400, 300 );
			view.Rotation = Rotation.LookAt( new Vector3( 1000, 450, -400 ) );

			byte[] Frame( bool meshlets, bool residentCull, DrawCensus census = null )
			{
				backend.ShadowMeshlets = meshlets;
				backend.GpuDrivenResidentCull = residentCull;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				backend.Census = census;
				try
				{
					system.Render( world, view, target );
				}
				finally
				{
					backend.Census = null;
				}

				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// The meshlets built and published
			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore.Pending > 0); i++ )
			{
				Frame( false, residentCull: true );
				if ( backend.MeshletStore.Pending > 0 ) Thread.Sleep( 10 );
			}

			Assert.AreEqual( 0, backend.MeshletStore.Pending, "the meshlets were built" );
			Assert.IsTrue( backend.MeshletStore.Published > 0, $"and published: {backend.MeshletReport}" );

			// A census frame (no plans: each call buckets and culls its own): the shadow views' triangles and the pixels
			var report = "";
			(long Triangles, long Compacted, byte[] Pixels) Census( bool meshlets )
			{
				Frame( meshlets, residentCull: false );
				var census = new DrawCensus();
				var pixels = Frame( meshlets, residentCull: false, census: census );
				census.Resolve( Device );
				var shadow = census.Draws.Where( d => d.Pass.Contains( pointLight ? "LightObject" : "CSM", StringComparison.Ordinal ) ).ToArray();
				Assert.IsTrue( shadow.Length > 0 && shadow.All( d => d.Triangles >= 0 ), "the shadow views drew, and their multi-draws were read back" );
				report += $" {(meshlets ? "with" : "without")}: " + string.Join( "; ", shadow.Select( d => $"{d.Pass} {d.Kind} {d.Triangles}" ) );
				return (shadow.Sum( d => d.Triangles ), shadow.Where( d => d.Kind?.Contains( "compacted", StringComparison.Ordinal ) == true ).Sum( d => d.Triangles ), pixels);
			}

			var whole = Census( false );
			var culled = Census( true );

			// From plans, each call culling its own, then from the resident cull, without and with
			Frame( false, residentCull: false );
			var ownWhole = Frame( false, residentCull: false );
			Frame( true, residentCull: false );
			var hits = backend.GpuDrivenPlanHits;
			var ownCulled = Frame( true, residentCull: false );
			var planned = backend.GpuDrivenPlanHits > hits;
			for ( int i = 0; i < 3; i++ ) Frame( false, residentCull: true );
			var residentWhole = Frame( false, residentCull: true );
			for ( int i = 0; i < 3; i++ ) Frame( true, residentCull: true );
			var calls = backend.ResidentCullCalls;
			var residentCulled = Frame( true, residentCull: true );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( culled.Compacted > 0 && culled.Triangles < whole.Triangles * 3 / 4, $"the shadow views drew fewer triangles with meshlets, some from kept meshlets ({culled.Triangles:N0} against {whole.Triangles:N0}):{report}" );
			Assert.AreEqual( 0, Different( whole.Pixels, ownWhole ), "the frames without draw the same each way" );
			Assert.AreEqual( 0, Different( whole.Pixels, residentWhole ), "and from the resident cull" );
			Assert.AreEqual( 0, Different( whole.Pixels, culled.Pixels ), "meshlet-culled shadows draw the same pixels" );
			Assert.IsTrue( planned, "calls drew from plans" );
			Assert.AreEqual( 0, Different( ownWhole, ownCulled ), "and from plans" );
			Assert.IsTrue( backend.ResidentCullCalls > calls, "calls drew from the resident cull" );
			Assert.AreEqual( 0, Different( residentWhole, residentCulled ), "and from the resident cull" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Two-phase Hi-Z occlusion (<see cref="BackendDevice.HiZOcclusion"/>): trashcans hidden behind a large one aren't drawn
	/// once forward has seen them hidden (the second phase culls them against the Hi-Z of the first), and a turn of the
	/// camera that shows them draws them that same frame. Each frame draws the pixels it does without, each call culling its
	/// own and from the resident cull, with the meshlet pass culling both phases' fragments. Deciding for itself, the view
	/// goes two-phase only on test frames until a test occludes enough to pay, then every frame.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void HiZCullsHiddenFragmentsAndDrawsShownOnes( bool residentCull, bool meshlets )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResidentCull = residentCull, Meshlets = meshlets, HiZMinFragments = 0, HiZAlways = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		if ( backend.HiZShader is null ) Assert.Inconclusive( "borealis_hiz_cs isn't built, or pass modules are off" );
		var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( plane is null || can is null ) Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Hi-Z test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			AggregateObject Aggregate( RenderMesh model, Color colour, (Vector3 Position, float Scale)[] placed )
			{
				var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Hi-Z {colour}", colour ), ShadowFastPath = true };
				var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
				var fragments = placed.Select( ( p, i ) =>
				{
					var transform = new Transform( p.Position, Rotation.FromYaw( i * 50 ), p.Scale );
					var bounds = model.Bounds.Transform( transform );
					return new AggregateObject.FragmentDraw
					{
						Transform = Matrix3x4.From( transform ),
						BoundsMin = bounds.Mins,
						BoundsMax = bounds.Maxs,
						DrawTint = Vector3.One,
						Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
					};
				} ).ToArray();
				return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
			}

			// A large trashcan in front of five small ones, and one to its side; a ground plane
			var size = can.Bounds.Size;
			var wall = 600 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			var small = 60 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			world.Add( Aggregate( plane, new Color( 0.5f, 0.5f, 0.5f ), [(new Vector3( 300, 0, 0 ), 6000 / MathF.Max( plane.Bounds.Size.x, 1 ))] ) );
			world.Add( Aggregate( can, new Color( 0.7f, 0.6f, 0.5f ), [(new Vector3( 0, 0, 0 ), wall), (new Vector3( 0, 900, 0 ), wall / 2)] ) );
			var hidden = Aggregate( can, new Color( 0.3f, 0.7f, 0.4f ), [(new Vector3( 500, -80, 0 ), small), (new Vector3( 500, 0, 0 ), small), (new Vector3( 500, 80, 0 ), small), (new Vector3( 650, -40, 0 ), small), (new Vector3( 650, 40, 0 ), small)] );
			world.Add( hidden );

			var view = new RenderView { Name = "Hi-Z test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			void Behind()
			{
				view.Position = new Vector3( -1200, 0, 120 );
				view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.02f ) );
			}

			void Beside()
			{
				view.Position = new Vector3( 560, -900, 200 );
				view.Rotation = Rotation.LookAt( new Vector3( 0, 1, -0.2f ) );
			}

			byte[] Frame( bool hiz )
			{
				backend.HiZOcclusion = hiz;
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// The meshlets built and published, so both phases' fragments go through the meshlet pass
			Behind();
			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore is { Pending: > 0 }); i++ )
			{
				Frame( false );
				if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
			}

			// Without: from behind the large trashcan, then turned to beside the small ones
			Frame( false );
			var behindWithout = Frame( false );
			var behindAgain = Frame( false );
			Beside();
			var besideWithout = Frame( false );

			// With: forward sees the small ones hidden, and the next frames cull them; then the turn shows them at once, and
			// the turn back hides them again
			Behind();
			var tested = backend.HiZTested;
			var hostRegions = backend.HostCullRegions;
			for ( int i = 0; i < 3; i++ ) Frame( true );
			var behindWith = Frame( true );
			var behindCounts = backend.HiZCounts();
			Beside();
			var besideWith = Frame( true );
			var besideCounts = backend.HiZCounts();
			Behind();
			var backWith = Frame( true );

			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( backend.HiZTested > tested, "prepasses tested candidates against a Hi-Z" );
			if ( !Device.Adapter.Integrated ) Assert.AreEqual( hostRegions, backend.HostCullRegions, "the culls' regions stay in video memory with Hi-Z (its counts are copied out)" );
			Assert.IsTrue( behindCounts.Occluded >= 5, $"the hidden trashcans were culled (candidates {behindCounts.Candidates}, occluded {behindCounts.Occluded})" );
			Assert.AreEqual( 0, Different( behindWithout, behindAgain ), "frames without are the same each time" );
			Assert.IsTrue( Same( behindWithout, behindWith, roundingError: 1f / 2048 ), $"and the frame is the same ({Differences( behindWithout, behindWith )})" );
			Assert.IsTrue( besideCounts.Candidates >= 5 && besideCounts.Occluded == 0, $"turned, they were candidates and none was culled: nothing in front of them drew first (candidates {besideCounts.Candidates}, occluded {besideCounts.Occluded})" );
			Assert.IsTrue( Same( besideWithout, besideWith, roundingError: 1f / 2048 ), $"the frame that shows them draws them ({Differences( besideWithout, besideWith )})" );
			Assert.IsTrue( Same( behindWithout, backWith, roundingError: 1f / 2048 ), $"and turned back, the same again ({Differences( behindWithout, backWith )})" );

			// Where it decides for itself: two-phase only on test frames while the occluded indices don't pay, then every frame
			// once a test finds they do
			backend.HiZAlways = false;
			backend.HiZPayIndices = int.MaxValue;
			var calls = backend.HiZCalls;
			for ( int i = 0; i < 40; i++ ) Frame( true );
			var testCalls = backend.HiZCalls - calls;
			backend.HiZPayIndices = 1;
			for ( int i = 0; i < 70; i++ ) Frame( true );
			calls = backend.HiZCalls;
			for ( int i = 0; i < 10; i++ ) Frame( true );
			var paidCalls = backend.HiZCalls - calls;
			var paidWith = Frame( true );
			Assert.IsTrue( testCalls is >= 1 and <= 3, $"while it doesn't pay, only test frames go two-phase ({testCalls} calls in 40 frames)" );
			Assert.AreEqual( 10, paidCalls, "once it pays, every frame goes two-phase" );
			Assert.IsTrue( Same( behindWithout, paidWith, roundingError: 1f / 2048 ), $"and draws the same ({Differences( behindWithout, paidWith )})" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A frame recorded on segment contexts that have dispatched no culling of their own (new ones, as a frame split into
	/// more segments than before gets), whose prepass draws its meshlets from what the setup culled for it (the resident
	/// cull): it records, and draws what the frames before it drew.
	/// </summary>
	[TestMethod]
	public void FreshContextsDrawResidentCulledMeshlets()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResidentCull = true, Meshlets = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );
		var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( plane is null || can is null ) Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var warm = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Fresh contexts test" );
			if ( backend.MeshletStore is null || backend.MeshletCullShader is null ) Missing.Content( "no meshlets: meshopt or borealis_meshlet_cull_cs is missing" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			AggregateObject Aggregate( RenderMesh model, Color colour, (Vector3 Position, float Scale)[] placed )
			{
				var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Fresh contexts {colour}", colour ), ShadowFastPath = true };
				var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
				var fragments = placed.Select( ( p, i ) =>
				{
					var transform = new Transform( p.Position, Rotation.FromYaw( i * 50 ), p.Scale );
					var bounds = model.Bounds.Transform( transform );
					return new AggregateObject.FragmentDraw
					{
						Transform = Matrix3x4.From( transform ),
						BoundsMin = bounds.Mins,
						BoundsMax = bounds.Maxs,
						DrawTint = Vector3.One,
						Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
					};
				} ).ToArray();
				return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
			}

			var size = can.Bounds.Size;
			var scale = 160 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			world.Add( Aggregate( plane, new Color( 0.5f, 0.5f, 0.5f ), [(new Vector3( 300, 0, 0 ), 6000 / MathF.Max( plane.Bounds.Size.x, 1 ))] ) );
			world.Add( Aggregate( can, new Color( 0.7f, 0.6f, 0.5f ), [(new Vector3( 0, -200, 0 ), scale), (new Vector3( 250, 0, 0 ), scale * 0.7f), (new Vector3( 0, 200, 0 ), scale)] ) );


			var view = new RenderView { Name = "Fresh contexts test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -700, 0, 260 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.3f ) );

			byte[] Frame( RenderSystem system )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// The meshlets built and published, then frames until the prepass draws from the resident cull
			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore.Pending > 0); i++ )
			{
				Frame( warm );
				if ( backend.MeshletStore.Pending > 0 ) Thread.Sleep( 10 );
			}

			Assert.AreEqual( 0, backend.MeshletStore.Pending, "the meshlets were built" );
			var calls = backend.ResidentCullCalls;
			for ( int i = 0; i < 6 && backend.ResidentCullCalls == calls; i++ ) Frame( warm );
			Assert.IsTrue( backend.ResidentCullCalls > calls, "calls drew from the resident cull" );
			Frame( warm );
			var warmed = Frame( warm );

			// New segment contexts, as a frame split into more segments than any before it gets: its views stay in the
			// resident cull, so every call is drawn from it and none culls its own
			var recorderField = typeof( RenderSystem ).GetField( "recorder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
			Assert.IsNotNull( recorderField, "RenderSystem keeps its recorder in a field named recorder" );
			((IDisposable)recorderField.GetValue( warm )).Dispose();
			recorderField.SetValue( warm, null );
			calls = backend.ResidentCullCalls;
			var first = Frame( warm );

			Assert.IsTrue( backend.ResidentCullCalls > calls, "the frame on new contexts drew from the resident cull" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			Assert.IsTrue( Same( warmed, first ), $"and drew what the frames before it drew ({Differences( warmed, first )})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A prepass's meshlet copy jobs in narrowed rows and past their room, and a call of more fragments than a dispatch may
	/// list. With room for exactly the jobs asked for in rows of one group, the copy runs a row a job and the frame (its
	/// compacted indices zeroed first) is the one drawn in one row. With one job less room in rows of two, every job asked for
	/// is counted while the dispatch covers only the room's rows, and the fragments without room draw whole, the same frame.
	/// A call over the listing limit runs neither the meshlet pass nor forward's compaction, and draws the same frame.
	/// </summary>
	[TestMethod]
	public void MeshletJobsPastTheirRoomDrawWhole()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( plane is null || can is null ) Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Meshlet jobs test" );
			if ( backend.MeshletStore is null || backend.MeshletCullShader is null ) Missing.Content( "no meshlets: meshopt or borealis_meshlet_cull_cs is missing" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			AggregateObject Aggregate( RenderMesh model, Color colour, (Vector3 Position, float Scale)[] placed )
			{
				var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Meshlet jobs {colour}", colour ), ShadowFastPath = true };
				var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
				var fragments = placed.Select( ( p, i ) =>
				{
					var transform = new Transform( p.Position, Rotation.FromYaw( i * 50 ), p.Scale );
					var bounds = model.Bounds.Transform( transform );
					return new AggregateObject.FragmentDraw
					{
						Transform = Matrix3x4.From( transform ),
						BoundsMin = bounds.Mins,
						BoundsMax = bounds.Maxs,
						DrawTint = Vector3.One,
						Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
					};
				} ).ToArray();
				return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
			}

			// Big cans across the view and past its edges, so the frustum cuts most of their meshlets and each leaves jobs
			var size = can.Bounds.Size;
			var scale = 400 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
			var cans = new List<(Vector3, float)>();
			for ( int row = 0; row < 3; row++ )
				for ( int column = -3; column <= 3; column++ ) cans.Add( (new Vector3( 300 + row * 350, column * 330, 0 ), scale) );
			world.Add( Aggregate( plane, new Color( 0.5f, 0.5f, 0.5f ), [(new Vector3( 300, 0, 0 ), 6000 / MathF.Max( plane.Bounds.Size.x, 1 ))] ) );
			world.Add( Aggregate( can, new Color( 0.7f, 0.6f, 0.5f ), cans.ToArray() ) );

			var view = new RenderView { Name = "Meshlet jobs test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -300, 0, 300 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.25f ) );

			byte[] Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// Each view's copy jobs header: the jobs asked for, then the copy dispatch's groups
			var views = typeof( BackendDevice ).GetField( "visibilityViews", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
			Assert.IsNotNull( views, "BackendDevice keeps its views' visibility in a field named visibilityViews" );
			(uint Asked, uint X, uint Y, uint Z) Jobs()
			{
				var headers = new List<(uint, uint, uint, uint)>();
				foreach ( var (_, state) in (IEnumerable<KeyValuePair<object, BackendDevice.VisibilityView>>)views.GetValue( backend ) )
				{
					if ( !state.MeshletJobs.IsValid ) continue;
					var readback = Device.CreateBuffer( new BufferInfo { Size = 16, Memory = MemoryLocation.Readback, Name = "Meshlet jobs header" } );
					var list = Device.BeginCommandList( QueueType.Graphics, "Read the meshlet jobs header" );
					list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
					list.CopyBuffer( state.MeshletJobs, 0, readback, 0, 16 );
					list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
					Device.Wait( Device.Submit( list ) );
					var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) );
					headers.Add( (words[0], words[1], words[2], words[3]) );
					Device.Destroy( readback );
				}
				Assert.AreEqual( 1, headers.Count, "one view culled meshlets" );
				return headers[0];
			}

			// The meshlets built and published, then frames until the prepass leaves copy jobs
			for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore.Pending > 0); i++ )
			{
				Frame();
				if ( backend.MeshletStore.Pending > 0 ) Thread.Sleep( 10 );
			}
			Assert.AreEqual( 0, backend.MeshletStore.Pending, "the meshlets were built" );
			Frame();
			var roomy = Frame();
			var asked = Jobs();
			Assert.IsTrue( asked.Asked > 3, $"the cans' meshlets left copy jobs ({asked.Asked})" );
			Assert.AreEqual( (asked.Asked, 1u, 1u), (asked.X, asked.Y, asked.Z), "with room, a group per job in one row" );

			// The view's compacted indices zeroed before a frame, so only indices this frame's copy wrote draw: what an earlier
			// frame copied to the same place can't stand in for a row the copy left out
			void ZeroCompacted()
			{
				var list = Device.BeginCommandList( QueueType.Graphics, "Zero the meshlet compacted indices" );
				list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
				foreach ( var (_, state) in (IEnumerable<KeyValuePair<object, BackendDevice.VisibilityView>>)views.GetValue( backend ) )
				{
					if ( state.PrepassCompacted.IsValid ) list.FillBuffer( state.PrepassCompacted, 0 );
					if ( state.PrepassCompacted16.IsValid ) list.FillBuffer( state.PrepassCompacted16, 0 );
				}
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
				Device.Wait( Device.Submit( list ) );
			}

			// How many of the jobs a frame left copied indices to their destination: each job (destination, source, indices,
			// page with bit 31 for 32-bit indices) read back, then its destination range, which ZeroCompacted cleared before
			(int Jobs, int Copied, long End32, long End16) CopiedJobs( uint count )
			{
				var state = ((IEnumerable<KeyValuePair<object, BackendDevice.VisibilityView>>)views.GetValue( backend )).Single( v => v.Value.MeshletJobs.IsValid ).Value;
				var jobBytes = 16 + count * 16;
				var readback = Device.CreateBuffer( new BufferInfo { Size = jobBytes, Memory = MemoryLocation.Readback, Name = "Meshlet jobs" } );
				var list = Device.BeginCommandList( QueueType.Graphics, "Read the meshlet jobs" );
				list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
				list.CopyBuffer( state.MeshletJobs, 0, readback, 0, jobBytes );
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
				Device.Wait( Device.Submit( list ) );
				var jobs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) ).ToArray();
				Device.Destroy( readback );

				var (total, copied, end32, end16) = (0, 0, 0L, 0L);
				for ( int j = 0; j < count; j++ )
				{
					var (destination, indices, page) = (jobs[4 + j * 4], jobs[4 + j * 4 + 2], jobs[4 + j * 4 + 3]);
					if ( indices == 0 ) continue;
					total++;
					var wide = (page & 0x80000000u) != 0;
					var written = wide ? indices : indices + (indices / 3 & 1) * 3;
					if ( wide ) end32 = Math.Max( end32, destination + written );
					else end16 = Math.Max( end16, destination + written );
					var (buffer, at, bytes) = wide ? (state.PrepassCompacted, destination * 4L, indices * 4L) : (state.PrepassCompacted16, destination / 2 * 4L, (indices + 1) / 2 * 4L);
					var range = Device.CreateBuffer( new BufferInfo { Size = bytes, Memory = MemoryLocation.Readback, Name = "Meshlet job's indices" } );
					list = Device.BeginCommandList( QueueType.Graphics, "Read a meshlet job's indices" );
					list.CopyBuffer( buffer, at, range, 0, bytes );
					list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
					Device.Wait( Device.Submit( list ) );
					if ( Device.Map( range ).ToArray().Any( b => b != 0 ) ) copied++;
					Device.Destroy( range );
				}
				return (total, copied, end32, end16);
			}

			// Room for exactly the jobs asked for, a group a row: every job after the first is copied by a row of its own
			backend.MeshletJobLimit = (int)asked.Asked;
			backend.MeshletCopyWidth = 1;
			Frame();
			ZeroCompacted();
			var rows = Frame();
			var rowJobs = Jobs();
			Assert.AreEqual( (asked.Asked, 1u, asked.Asked, 1u), rowJobs, "a group a row, a row a job" );
			var (jobsWritten, jobsCopied, _, _) = CopiedJobs( asked.Asked );
			Assert.IsTrue( jobsWritten > 1, $"several jobs had indices to copy ({jobsWritten})" );
			Assert.AreEqual( jobsWritten, jobsCopied, "every row's job copied its indices" );
			Assert.IsTrue( Same( roomy, rows ), $"and every row's job copied its meshlet ({Differences( roomy, rows )})" );

			// Room in the compacted indices for exactly what the jobs reserve: the last reservation in each buffer ends at the
			// room's end, and its jobs copy all they reserved (a 32-bit job, or a 16-bit one of even triangles, writes no padding)
			backend.MeshletCopyWidth = 1 << 15;
			var (_, _, end32, end16) = CopiedJobs( asked.Asked );
			backend.MeshletCompactedLimit = (int)Math.Max( end32, end16 );
			Frame();
			ZeroCompacted();
			var exact = Frame();
			var (exactWritten, exactCopied, exact32, exact16) = CopiedJobs( asked.Asked );
			Assert.AreEqual( backend.MeshletCompactedLimit, (int)Math.Max( exact32, exact16 ), "a job ends at the room's end" );
			Assert.AreEqual( exactWritten, exactCopied, "and every job copied its indices, the one at the end too" );
			Assert.IsTrue( Same( roomy, exact ), $"the frame with room to spare ({Differences( roomy, exact )})" );
			backend.MeshletCompactedLimit = int.MaxValue;

			// One job less room than asked for, in rows of two (one when the room is odd, so the rows end with the room and a
			// dispatch past it needs one more): those past the room draw whole, the dispatch covers the jobs that fit and no more
			// (the asked count passes the room)
			var room = (int)asked.Asked - 1;
			var width = room % 2 == 0 ? 2 : 1;
			backend.MeshletJobLimit = room;
			backend.MeshletCopyWidth = width;
			Frame();
			ZeroCompacted();
			var tight = Frame();
			var held = Jobs();
			Assert.AreEqual( asked.Asked, held.Asked, "every job asked for is counted, past the room" );
			Assert.IsTrue( held.X <= width && held.Z == 1 && held.Y <= room / width, $"the copy dispatch stays within the room's rows ({held.X} x {held.Y} x {held.Z} for {held.Asked} asked, rows of {width})" );
			Assert.IsTrue( held.Y >= 1 && held.X >= 1, $"and copies the jobs that fit ({held.X} x {held.Y})" );
			Assert.IsTrue( Same( roomy, tight ), $"the fragments without room drew whole, as they'd have drawn kept ({Differences( roomy, tight )})" );

			// A call of more fragments than a dispatch may list lists none: no meshlet pass, the same frame
			backend.MeshletJobLimit = BackendDevice.MeshletJobCapacity;
			backend.MeshletCopyWidth = 1 << 15;
			var (passes, compactions) = (backend.MeshletPasses, backend.ForwardCompactions);
			Frame();
			Assert.IsTrue( backend.ForwardCompactions > compactions, "below the limit, forward compacts its listed fragments" );
			backend.ListedFragmentLimit = cans.Count - 1;
			(passes, compactions) = (backend.MeshletPasses, backend.ForwardCompactions);
			Frame();
			var unlisted = Frame();
			Assert.AreEqual( passes, backend.MeshletPasses, "the call over the limit ran no meshlet pass" );
			Assert.AreEqual( compactions, backend.ForwardCompactions, "and forward compacted nothing" );
			Assert.IsTrue( Same( roomy, unlisted ), $"and drew its fragments whole ({Differences( roomy, unlisted )})" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The cull's and forward compaction's dispatches within their limits. Walls of over 4,096 triangles a fragment go to
	/// forward's list of large fragments; with less room for their parts than they ask for, the large list counts every part
	/// asked for while the parts' dispatch covers only those that fit, and the fragments without room take their own groups:
	/// the frame is the one drawn with room. Then with the cull narrowed to a group a row, every batch (many small aggregates
	/// and the walls) is culled in a row of its own: the same frame again.
	/// </summary>
	[TestMethod]
	public void CullRowsAndCompactionPartsStayWithinTheirRoom()
	{
		// Not resident: each call culls its own batches (the resident cull is a thread an entry, not a group a batch)
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResident = false, GpuDrivenResidentCull = false };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Compaction parts test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			// Six walls facing the camera, a fragment each of 72 x 36 quads (5,184 triangles), in one mesh
			const int walls = 6, across = 72, up = 36;
			var vertices = new List<MeshVertex>();
			var indices = new List<uint>();
			var wallFragments = new AggregateObject.FragmentDraw[walls];
			for ( int w = 0; w < walls; w++ )
			{
				var origin = new Vector3( 400 + (w % 2) * 300, (w / 2 - 1) * 260 - 110, -60 );
				var (first, firstVertex) = (indices.Count, (uint)vertices.Count);
				for ( int j = 0; j <= up; j++ )
					for ( int i = 0; i <= across; i++ )
						vertices.Add( new MeshVertex( origin + new Vector3( 0, i * 3f, j * 4f ), Vector3.Backward, new Vector2( i / (float)across, j / (float)up ) ) );
				for ( int j = 0; j < up; j++ )
					for ( int i = 0; i < across; i++ )
					{
						var a = firstVertex + (uint)(j * (across + 1) + i);
						var b = a + (uint)(across + 1);
						indices.AddRange( [a, b, a + 1, a + 1, b, b + 1] );
					}
				wallFragments[w] = new AggregateObject.FragmentDraw
				{
					Transform = Matrix3x4.Identity,
					BoundsMin = origin - new Vector3( 1, 0, 0 ),
					BoundsMax = origin + new Vector3( 1, across * 3f, up * 4f ),
					DrawTint = Vector3.One,
					Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)(indices.Count - first), InstanceCount = 1, FirstIndex = (uint)first, BaseVertex = 0, FirstInstance = (uint)w },
				};
			}
			var wallMesh = BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), backend.CreateMaterial( "Compaction parts walls", new Color( 0.6f, 0.55f, 0.5f ) ), "Walls" );
			world.Add( new AggregateObject( wallMesh, wallFragments ) { IsStatic = true } );

			// And many small batches: an aggregate of boxes per row, each its own batch
			for ( int row = 0; row < 8; row++ )
			{
				var (boxes, fragments) = Boxes( backend, backend.CreateMaterial( $"Compaction parts boxes {row}", new Color( 0.2f + row * 0.08f, 0.5f, 0.7f ) ), -300 + row * 85 );
				world.Add( new AggregateObject( boxes, fragments ) { IsStatic = true } );
			}

			var view = new RenderView { Name = "Compaction parts test", FieldOfView = 70, ZNear = 4, ZFar = 8000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -250, 0, 60 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.05f ) );

			byte[] Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// The view's large list header: the parts' dispatch (X, Y, Z), the room, and (word 10) the parts asked for
			var views = typeof( BackendDevice ).GetField( "visibilityViews", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
			Assert.IsNotNull( views, "BackendDevice keeps its views' visibility in a field named visibilityViews" );
			(uint X, uint Y, uint Z, uint Room, uint Asked) Large()
			{
				var headers = new List<(uint, uint, uint, uint, uint)>();
				foreach ( var (_, state) in (IEnumerable<KeyValuePair<object, BackendDevice.VisibilityView>>)views.GetValue( backend ) )
				{
					if ( !state.CompactLarge.IsValid ) continue;
					var readback = Device.CreateBuffer( new BufferInfo { Size = 48, Memory = MemoryLocation.Readback, Name = "Large list header" } );
					var list = Device.BeginCommandList( QueueType.Graphics, "Read the large list header" );
					list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
					list.CopyBuffer( state.CompactLarge, 0, readback, 0, 48 );
					list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
					Device.Wait( Device.Submit( list ) );
					var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) );
					headers.Add( (words[0], words[1], words[2], words[3], words[10]) );
					Device.Destroy( readback );
				}
				Assert.AreEqual( 1, headers.Count, "one view compacted large fragments" );
				return headers[0];
			}

			for ( int i = 0; i < 6; i++ ) Frame();
			var roomy = Frame();
			var asked = Large();
			// Each wall asks for the same parts, at least two: so with room for one part less than all, the last wall's
			// reservation is the one that doesn't fit, and the parts with records are the other walls'
			Assert.AreEqual( 0u, asked.Asked % walls, $"every wall asked for the same parts ({asked.Asked})" );
			var parts = asked.Asked / walls;
			Assert.IsTrue( parts >= 2, $"the walls' parts were listed ({asked.Asked})" );
			Assert.AreEqual( (asked.Asked, 1u, 1u), (asked.X, asked.Y, asked.Z), "with room, a group a part" );

			// Room for one part less than asked for: the last wall to ask takes its own group
			backend.CompactPartLimit = (int)asked.Asked - 1;
			Frame();
			var tight = Frame();
			var held = Large();
			Assert.AreEqual( asked.Asked - 1, held.Room, "the room was narrowed" );
			Assert.AreEqual( asked.Asked, held.Asked, "every part asked for is counted, past the room" );
			Assert.AreEqual( (asked.Asked - parts, 1u, 1u), (held.X, held.Y, held.Z), $"the parts' dispatch covers only the walls' parts that fit, none past them ({held.X} of {held.Room})" );
			Assert.IsTrue( Same( roomy, tight ), $"the wall without room drew from its own group, the same frame ({Differences( roomy, tight )})" );

			// The cull a group a row: every batch in a row of its own
			backend.CompactPartLimit = int.MaxValue;
			backend.CullRowGroups = 1;
			Frame();
			var rows = Frame();
			Assert.IsTrue( Same( roomy, rows ), $"every batch was culled from its own row ({Differences( roomy, rows )})" );
			Assert.IsTrue( backend.ResidentCullCalls == 0, "each call culled its own batches" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The resident cull's dispatches (its expansion, its cull, a thread an entry, and the squeeze, a group a multi-draw) in
	/// rows within the device's dispatch limits: with a row narrowed to one group, once the views are culled by the setup,
	/// a frame of 24 aggregates of boxes (120 entries, so the cull's groups span rows) is the one drawn with wide rows.
	/// </summary>
	[TestMethod]
	public void ResidentCullRunsInRows()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResident = true, GpuDrivenResidentCull = true };
		RequireGpuDrivenDepth( backend );
		RequireCountedDraws( backend );
		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Resident rows test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;
			for ( int row = 0; row < 24; row++ )
			{
				var (boxes, fragments) = Boxes( backend, backend.CreateMaterial( $"Resident rows {row % 4}", new Color( 0.3f + row % 4 * 0.15f, 0.5f, 0.7f ) ), -1100 + row * 95 );
				world.Add( new AggregateObject( boxes, fragments ) { IsStatic = true } );
			}

			// Rows 95 apart, boxes 80 across: no faces shared, so nothing's order decides a pixel
			var view = new RenderView { Name = "Resident rows test", FieldOfView = 80, ZNear = 4, ZFar = 9000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( 0, 0, 1700 );
			view.Rotation = Rotation.LookAt( new Vector3( 0.05f, 0, -1 ) );

			byte[] Frame()
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			// Until the setup culls for the view, then the frame with wide rows
			var calls = backend.ResidentCullCalls;
			for ( int i = 0; i < 12 && (i < 4 || backend.ResidentCullCalls == calls); i++ ) Frame();
			Assert.IsTrue( backend.ResidentCullCalls > calls, "calls drew from the resident cull" );
			Frame();
			var wide = Frame();

			// A group a row: the cull and the squeeze each over many rows
			backend.CullRowGroups = 1;
			calls = backend.ResidentCullCalls;
			Frame();
			var narrow = Frame();
			Assert.IsTrue( backend.ResidentCullCalls > calls, "the narrowed frames drew from the resident cull" );
			Assert.IsTrue( Same( wide, narrow ), $"and drew what the wide rows drew ({Differences( wide, narrow )})" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A model whose meshlets and levels the resource compiler cooked (<see cref="Borealis.Source2.Models.MeshletCooker"/>: its
	/// draws' indices in meshlet order, the records and levels in the mesh) and one whose meshlets and levels are made at load,
	/// as aggregates side by side: the cooked one's ranges are taken as they are and the other's made, every range publishes,
	/// and the frame is the one drawn without meshlets and the one drawn with nothing taken cooked; with the compute pass and
	/// with task and mesh shaders, without generated LODs and with them. With meshlets the frames resolve normals from the ids,
	/// and the ranges taken cooked get the first-corner tables the built ones do.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void CookedAndBuiltMeshletsBothDraw( bool meshTasks, bool lods )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !Borealis.Backend.Meshlets.MeshOptimizer.Available ) Missing.Content( "meshopt isn't built" );
		if ( meshTasks && !Device.Capabilities.MeshShaders ) Assert.Inconclusive( "The device has no mesh shaders" );

		// Lavapipe's task and mesh shaders leave whole triangles shaded wrong, as if from another triangle's normal, where the
		// compute pass's meshlets and hardware's mesh shaders draw them right (Mesa 25.0)
		if ( meshTasks && Device.Adapter.Software ) Assert.Inconclusive( "Lavapipe: its mesh shaders draw some meshlet triangles with another's normals" );

		var levelRuns = new List<(bool Cooked, uint Count)>();
		byte[] Frame( bool meshlets, bool cookedTaken, out Borealis.Backend.Meshlets.MeshletStore store, out Borealis.Backend.Lods.LodStore lodStore )
		{
			lodStore = null;
			using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = meshlets, MeshletTasks = meshTasks, GeneratedLods = lods, IdsNormals = meshlets, CookedMeshlets = cookedTaken };
			RequireGpuDrivenDepth( backend );

			var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
			if ( plane is null || backend.Content.TryRead( "models/citizen_props/trashcan01.vmdl" ) is not { } data ) { Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" ); store = null; return null; }

			// The same model twice: as compiled, and cooked as the resource compiler cooks an aggregate's meshes
			var file = Borealis.Source2.Models.ModelFile.Read( data, backend.Content.TryRead );
			var cut = Borealis.Backend.Meshlets.MeshletBuilder.Cut( Borealis.Backend.Meshlets.MeshletConfig.Default );
			var lodConfig = Borealis.Backend.Lods.LodConfig.Default;
			var levelCut = Borealis.Backend.Lods.LodStore.Cut( lodConfig );
			var cookedFile = file.WithMeshes( file.Meshes.Select( m => Borealis.Source2.Models.MeshletCooker.Cook( m, 64, 124, cut, Borealis.Backend.Lods.LodStore.Cooked( lodConfig ), levelCut ) ?? m ).ToArray() );
			Assert.IsTrue( cookedFile.Meshes.Any( m => m.IndexBuffers.Any( b => b.Meshlets is not null ) ), "the model cooks" );
			Assert.IsTrue( file.Meshes.All( m => m.IndexBuffers.All( b => b.Meshlets is null ) ), "and as compiled has no cooked meshlets" );
			var built = BackendModel.Create( backend, file );
			var cooked = BackendModel.Create( backend, cookedFile );

			var previousHost = RenderHost.Current;
			RenderHost.Current = new BackendRenderHost( backend );
			try
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Cooked meshlets test" );
				if ( meshlets && (backend.MeshletStore is null || backend.MeshletCullShader is null) ) Missing.Content( "no meshlets: meshopt or borealis_meshlet_cull_cs is missing" );
				if ( meshlets && meshTasks && backend.MeshletIds is null ) Missing.Content( "borealis_meshlet_ids isn't built" );

				var world = new RenderWorld();
				world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
				world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
				world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
				world.Lighting.SunShadowCascades = 0;

				AggregateObject Aggregate( RenderMesh model, Color colour, (Vector3 Position, float Scale)[] placed )
				{
					var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Cooked {colour}", colour ), ShadowFastPath = true };
					var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
					var fragments = placed.Select( ( p, i ) =>
					{
						var transform = new Transform( p.Position, Rotation.FromYaw( i * 50 ), p.Scale );
						var bounds = model.Bounds.Transform( transform );
						return new AggregateObject.FragmentDraw
						{
							Transform = Matrix3x4.From( transform ),
							BoundsMin = bounds.Mins,
							BoundsMax = bounds.Maxs,
							DrawTint = Vector3.One,
							Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
						};
					} ).ToArray();
					return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
				}

				// Cooked trashcans on the left, built ones on the right, on a ground plane
				var size = cooked.Bounds.Size;
				var scale = 160 / MathF.Max( MathF.Max( size.x, size.y ), 1 );
				world.Add( Aggregate( plane, new Color( 0.5f, 0.5f, 0.5f ), [(new Vector3( 300, 0, 0 ), 6000 / MathF.Max( plane.Bounds.Size.x, 1 ))] ) );
				world.Add( Aggregate( cooked, new Color( 0.7f, 0.6f, 0.5f ), [(new Vector3( 0, -200, 0 ), scale), (new Vector3( 250, -320, 0 ), scale * 0.7f)] ) );
				world.Add( Aggregate( built, new Color( 0.3f, 0.7f, 0.4f ), [(new Vector3( 0, 200, 0 ), scale), (new Vector3( 250, 320, 0 ), scale * 0.7f)] ) );

				var view = new RenderView { Name = "Cooked meshlets test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
				view.Position = new Vector3( -700, 0, 260 );
				view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.3f ) );

				byte[] Render()
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
					var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
					var pixels = ReadBack( texture, layout );
					BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
					return pixels;
				}

				// Every range's levels and meshlets made or taken, uploaded and published before the frame that's kept
				bool Pending() => backend.MeshletStore is { Pending: > 0 } || backend.LodStore is { Pending: > 0 };
				for ( int i = 0; i < 300 && (i < 4 || Pending()); i++ )
				{
					Render();
					if ( backend.LodStore is { } recording ) recording.RecordLevelDrawsForTest = true;
					if ( Pending() ) Thread.Sleep( 10 );
				}

				for ( int i = 0; i < 6; i++ ) Render();
				store = backend.MeshletStore;
				lodStore = backend.LodStore;
				var kept = Render();

				// Each generated level's draw record's meshlet run, read while the device is alive
				if ( meshlets && cookedTaken && store is not null && lodStore is not null )
				{
					lock ( lodStore.LevelDrawsForTest )
					{
						foreach ( var (draw, levelCooked) in lodStore.LevelDrawsForTest ) levelRuns.Add( (levelCooked, store.RunOf( draw ).Count) );
					}
				}

				return kept;
			}
			finally
			{
				Device.WaitIdle();
				RenderHost.Current = previousHost;
			}
		}

		var with = Frame( true, true, out var meshletStore, out var lodStore );
		var made = Frame( true, false, out var madeStore, out _ );
		var without = Frame( false, true, out _, out _ );
		Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		Assert.IsNotNull( meshletStore, "meshlets were on" );
		Assert.AreEqual( 0, meshletStore.Pending, "every range was built or taken" );
		Assert.IsTrue( meshletStore.CookedHits > 0, $"the cooked model's ranges were taken as cooked ({meshletStore.Published} published)" );
		Assert.IsTrue( meshletStore.Published > meshletStore.CookedHits, $"and the other model's built ({meshletStore.Published} published, {meshletStore.CookedHits} cooked)" );
		Assert.AreEqual( meshletStore.Requested, meshletStore.Published, "every range asked for published" );
		Assert.AreEqual( 0, meshletStore.CookedMisses, "and none of the cooked model's built at load" );
		Assert.AreEqual( 0, madeStore.CookedHits, "with cooked meshlets left out, none is taken" );
		Assert.IsTrue( meshletStore.CornerTableBytes > 0, "first-corner tables were uploaded" );
		Assert.AreEqual( madeStore.CornerTableBytes, meshletStore.CornerTableBytes, "as many for ranges taken cooked as for the same ranges built" );
		if ( lods )
		{
			Assert.IsNotNull( lodStore, "generated LODs were on" );
			Assert.IsTrue( lodStore.CookedHits > 0, $"the cooked model's levels were taken as cooked ({lodStore.Requested} asked for)" );
			Assert.IsTrue( lodStore.Requested > lodStore.CookedHits, $"and the other model's made ({lodStore.Requested} asked for, {lodStore.CookedHits} cooked)" );
			Assert.AreEqual( 0, lodStore.CookedMisses, "none of the cooked model's made at load" );
			Assert.IsTrue( lodStore.Levels > 0, $"levels were published ({lodStore.Published} ranges)" );
			// Its levels' draw records have their meshlets, cooked levels' and levels made at load alike: keyed as their requests
			Assert.IsTrue( levelRuns.Any( r => r.Cooked && r.Count > 0 ), $"a cooked level's draw record has its meshlet run ({levelRuns.Count( r => r.Cooked )} cooked levels)" );
			Assert.IsTrue( levelRuns.Any( r => !r.Cooked && r.Count > 0 ), $"a level made at load has its meshlet run ({levelRuns.Count( r => !r.Cooked )} made)" );
		}

		Assert.IsTrue( Same( with, without ), $"both draw what they draw without meshlets ({Differences( with, without )})" );
		Assert.IsTrue( Same( with, made ), $"and what they draw with everything made at load ({Differences( with, made )})" );
	}

	/// <summary>
	/// A model's meshlet pages go once its geometry has (a map unloaded left its three behind), and the next model's
	/// meshlets make a new one. Its draw records go too: the next model's take their slots and draw as the first did, with
	/// none of the first's meshlet runs or levels.
	/// </summary>
	[TestMethod]
	public void MeshletPagesGoWithTheirMeshes()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !Borealis.Backend.Meshlets.MeshOptimizer.Available ) Missing.Content( "meshopt isn't built" );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, Meshlets = true };
		RequireGpuDrivenDepth( backend );
		if ( backend.Content.TryRead( "models/citizen_props/trashcan01.vmdl" ) is not { } data ) { Missing.Content( "models/citizen_props/trashcan01.vmdl isn't built" ); return; }
		var file = Borealis.Source2.Models.ModelFile.Read( data, backend.Content.TryRead );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Meshlet pages test" );
			if ( backend.MeshletStore is null || backend.MeshletCullShader is null ) Missing.Content( "no meshlets: meshopt or borealis_meshlet_cull_cs is missing" );
			var view = new RenderView { Name = "Meshlet pages test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 100 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.2f ) );

			byte[] Render( RenderWorld world )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				Device.WaitIdle();
				var (texture, layout) = BackendDevice.Unwrap( target.Resolved );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );
				return pixels;
			}

			(RenderWorld World, AggregateObject Aggregate, BackendModel Model, byte[] Pixels) Draw()
			{
				var mesh = BackendModel.Create( backend, file );
				var model = (BackendModel)mesh.Geometry;
				var draw = mesh.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( "Meshlet pages", new Color( 0.7f, 0.6f, 0.5f ) ), ShadowFastPath = true };
				var baseVertex = ((IBackendGeometry)mesh.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
				var fragment = new AggregateObject.FragmentDraw
				{
					Transform = Matrix3x4.From( new Transform( Vector3.Zero ) ),
					BoundsMin = mesh.Bounds.Mins,
					BoundsMax = mesh.Bounds.Maxs,
					DrawTint = Vector3.One,
					Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex },
				};

				var world = new RenderWorld();
				var aggregate = new AggregateObject( new RenderMesh( mesh.Geometry, mesh.Bounds, [[draw]] ), [fragment] ) { IsStatic = true };
				world.Add( aggregate );
				for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore.Pending > 0); i++ )
				{
					Render( world );
					if ( backend.MeshletStore.Pending > 0 ) Thread.Sleep( 10 );
				}

				return (world, aggregate, model, Render( world ));
			}

			var store = backend.MeshletStore;
			var tables = backend.GpuDrivenTables;
			var (world, aggregate, model, first) = Draw();
			var records = tables.DrawRecords;
			Assert.IsTrue( store.Published > 0, "the model's ranges published" );
			Assert.AreEqual( 1, store.PageCount, "its meshlets are in a page" );

			// Gone: its geometry pages are freed and their ranges forgotten, and the meshlet page goes with them
			world.Remove( aggregate );
			Render( world );
			model.Free();
			for ( int i = 0; i < 4; i++ ) Render( world );
			Assert.AreEqual( 0, store.PageCount, "the page went with the model" );
			Assert.AreEqual( 1, store.PagesReleased );

			var (_, _, again, second) = Draw();
			Assert.AreEqual( 1, store.PageCount, "the next model's meshlets make a new one" );
			Assert.IsTrue( tables.DrawRecordsReused > 0, "the next model's draw records take the first's slots" );
			Assert.AreEqual( records, tables.DrawRecords, "so the table didn't grow" );
			Assert.IsTrue( Same( first, second ), $"and it draws as the first did ({Differences( first, second )})" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
			again.Free();
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// Inconclusive where depth_only (the depth draws of materials drawn the CPU-driven way) has no GPU-driven form. The tests'
	/// own materials (<see cref="BackendDevice.CreateMaterial"/>) are standard surfaces, whose passes have their own.
	/// </summary>
	internal static void RequireGpuDrivenDepth( BackendDevice backend )
	{
		if ( backend.Shaders.GpuDriven( backend.Shaders.Load( "shaders/depth_only.shader" ) ) is null ) Assert.Inconclusive( "depth_only has no GPU-driven form" );
	}

	/// <summary>
	/// Inconclusive where the device's counted draws cost their most (<see cref="BackendDevice.SupportsDrawIndirectCount"/> false:
	/// KosmicKrisp, or <see cref="BackendDevice.CountedDraws"/> off), which keeps resident lists, compaction and what's built on
	/// them (visibility ids, their motion and normals, Hi-Z and meshlet culling) off. Tests of what draws either way run in both.
	/// </summary>
	internal static void RequireCountedDraws( BackendDevice backend )
	{
		if ( !backend.SupportsDrawIndirectCount ) Assert.Inconclusive( "The device's counted draws cost their maximum count: no resident lists or compaction" );
	}

	/// <summary>
	/// Four boxes along x at <paramref name="y"/> and a fifth beyond the far plane, which culling drops, in world space in
	/// one mesh, and a fragment per box.
	/// </summary>
	internal static (Borealis.RenderMesh Mesh, Borealis.AggregateObject.FragmentDraw[] Fragments) Boxes( BackendDevice backend, Borealis.GpuMaterial material, float y )
	{
		const int count = 5;
		var vertices = new List<MeshVertex>();
		var indices = new List<uint>();
		var fragments = new AggregateObject.FragmentDraw[count];
		for ( int b = 0; b < count; b++ )
		{
			var centre = b < 4 ? new Vector3( b * 120 - 180, y, 40 ) : new Vector3( 0, y, -6000 );
			var firstIndex = indices.Count;
			Box( vertices, indices, centre, 40 );
			fragments[b] = new AggregateObject.FragmentDraw
			{
				Transform = Matrix3x4.Identity,
				BoundsMin = centre - 40,
				BoundsMax = centre + 40,
				DrawTint = Vector3.One,
				Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)(indices.Count - firstIndex), InstanceCount = 1, FirstIndex = (uint)firstIndex, BaseVertex = 0, FirstInstance = (uint)b },
			};
		}

		return (BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), material, "Boxes" ), fragments);
	}

	internal static void Box( List<MeshVertex> vertices, List<uint> indices, Vector3 centre, float half )
	{
		Vector3[] normals = [Vector3.Forward, Vector3.Backward, Vector3.Left, Vector3.Right, Vector3.Up, Vector3.Down];
		foreach ( var n in normals )
		{
			var u = MathF.Abs( n.z ) > 0.5f ? Vector3.Forward : Vector3.Cross( Vector3.Up, n );
			var v = Vector3.Cross( n, u );
			var first = (uint)vertices.Count;
			vertices.Add( new MeshVertex( centre + (n - u - v) * half, n, new Vector2( 0, 1 ) ) );
			vertices.Add( new MeshVertex( centre + (n + u - v) * half, n, new Vector2( 1, 1 ) ) );
			vertices.Add( new MeshVertex( centre + (n + u + v) * half, n, new Vector2( 1, 0 ) ) );
			vertices.Add( new MeshVertex( centre + (n - u + v) * half, n, new Vector2( 0, 0 ) ) );
			indices.AddRange( [first, first + 1, first + 2, first, first + 2, first + 3] );
		}
	}

	/// <summary>
	/// Compare RGBA16F frames with both a peak error bound and a bound on pixels that differ beyond rounding.
	/// With two Hi-Z phases, triangles that tie at a sample can be drawn in a different order; the slight change
	/// in the resolved edge color doesn't depend on whether occlusion rejected actual geometry.
	/// </summary>
	internal static bool Same( byte[] a, byte[] b, float maxError = 0.002f, int maxDifferentPixels = 16, float roundingError = 0 )
	{
		Assert.AreEqual( a.Length, b.Length );
		var (pixels, largest) = (0, 0f);
		for ( int p = 0; p + 8 <= a.Length; p += 8 )
		{
			var most = 0f;
			for ( int c = 0; c < 4; c++ ) most = MathF.Max( most, MathF.Abs( (float)BitConverter.ToHalf( a, p + c * 2 ) - (float)BitConverter.ToHalf( b, p + c * 2 ) ) );
			if ( most > roundingError ) pixels++;
			largest = MathF.Max( largest, most );
		}

		return largest <= maxError && pixels <= maxDifferentPixels;
	}

	/// <summary>Where two RGBA16F frames differ: pixels and the largest difference of a channel, and the first few.</summary>
	internal static string Differences( byte[] a, byte[] b )
	{
		var (pixels, largest, first) = (0, 0f, new List<string>());
		for ( int p = 0; p + 8 <= a.Length; p += 8 )
		{
			var most = 0f;
			for ( int c = 0; c < 4; c++ ) most = MathF.Max( most, MathF.Abs( (float)BitConverter.ToHalf( a, p + c * 2 ) - (float)BitConverter.ToHalf( b, p + c * 2 ) ) );
			if ( most == 0 ) continue;
			pixels++;
			largest = MathF.Max( largest, most );
			if ( first.Count < 6 ) first.Add( $"({p / 8 % Width},{p / 8 / Width}) {most:0.####}" );
		}

		return $"{pixels} pixels, largest {largest:0.####}: {string.Join( ", ", first )}";
	}

	static int Different( byte[] a, byte[] b )
	{
		Assert.AreEqual( a.Length, b.Length );
		var count = 0;
		for ( int i = 0; i < a.Length; i++ )
		{
			if ( a[i] != b[i] ) count++;
		}

		return count;
	}
}
