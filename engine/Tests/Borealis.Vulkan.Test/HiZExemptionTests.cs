using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Sandbox;
using System.IO;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// What two-phase Hi-Z occlusion (<see cref="BackendDevice.HiZOcclusion"/>) never tests. A large trashcan stays in view,
/// so its depth is in every first phase; objects appear behind and beside it (nothing has seen them, so they're left for the
/// second phase). An object that opts out of occlusion culling (<see cref="AggregateObject.OcclusionCulling"/>,
/// <see cref="MeshObject.OcclusionCulling"/>) and a material that moves its vertices past the bounds the tests read (an
/// alpha-tested surface that displaces them) are never tested: each has a trashcan whose bounds lie hidden while what it draws
/// is in plain view beside the large one, which a test would cull for good, as nothing ever sees it after.
/// </summary>
[TestClass]
[DoNotParallelize]
public class HiZExemptionTests : RenderGpuTest
{
	const int Width = 480, Height = 300;

	// Behind the large trashcan, and beside it in view
	static readonly Vector3 Hidden = new( 500, 0, 0 );
	static readonly Vector3 Shown = new( -200, 450, 0 );

	/// <summary>
	/// An aggregate's fragment, or a resident mesh, whose bounds are hidden while it's drawn in view: tested, it's culled;
	/// opted out, it draws as it does without Hi-Z, and nothing is culled.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void ObjectsThatOptOutAreNeverHiZTested( bool residentCull, bool mesh )
	{
		Scene( residentCull, meshlets: false, ( backend, model, appear ) =>
		{
			var material = backend.CreateMaterial( "Hi-Z liar", new Color( 0.3f, 0.7f, 0.4f ) );
			var draw = Largest( model ) with { Material = material, ShadowFastPath = true };
			var scale = Scale( model, 60 );
			RenderObject Liar( bool occlusionCulling )
			{
				if ( mesh )
				{
					// Its model's bounds moved from where it draws to behind the large trashcan
					var bounds = model.Bounds;
					var offset = (Hidden - Shown) / scale;
					var lying = new RenderMesh( model.Geometry, new BBox( bounds.Mins + offset, bounds.Maxs + offset ), [[draw]] );
					return new MeshObject( lying, new Transform( Shown, Rotation.Identity, scale ) ) { IsStatic = true, OcclusionCulling = occlusionCulling };
				}

				var hidden = model.Bounds.Transform( new Transform( Hidden, Rotation.Identity, scale ) );
				var aggregate = Aggregate( model, draw, [(new Transform( Shown, Rotation.Identity, scale ), hidden)] );
				aggregate.OcclusionCulling = occlusionCulling;
				return aggregate;
			}

			// Tested, it's culled from the frame it appears
			var (without, with, counts) = appear( () => [Liar( true )] );
			Assert.IsTrue( counts.Occluded >= 1, $"tested, the liar is culled (candidates {counts.Candidates}, occluded {counts.Occluded}; else this test shows nothing)" );
			Assert.IsFalse( GpuDrivenTests.Same( without, with, roundingError: 1f / 2048 ), "and missing from the frame" );

			// Opted out, it draws, and nothing is culled
			(without, with, counts) = appear( () => [Liar( false )] );
			Assert.AreEqual( 0L, counts.Occluded, $"opted out, nothing is culled (candidates {counts.Candidates})" );
			Assert.IsTrue( GpuDrivenTests.Same( without, with, roundingError: 1f / 2048 ), $"and it draws ({GpuDrivenTests.Differences( without, with )})" );
		} );
	}

	/// <summary>
	/// An alpha-tested surface that displaces its vertices from behind the large trashcan into view: its fragment's bounds
	/// enclose only where its vertices start (coarse), or enclose both (fine: only its meshlets' boxes lie hidden). Either way
	/// it's never a candidate, so neither its fragment nor its meshlets are tested, while an undisplaced alpha-tested trashcan
	/// hidden beside where it starts is still culled; and the displaced one is in view and draws from the frame it appears in
	/// as it does without Hi-Z.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void DisplacingMaterialsAreNeverHiZTested( bool residentCull, bool fine )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		if ( !File.Exists( Path.Combine( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		Scene( residentCull, meshlets: fine, ( backend, model, appear ) =>
		{
			// Alpha-tested surfaces, one moving its vertices by the offset (object space) from where they start to where they're seen
			var scale = Scale( model, 60 );
			var offset = (Shown - Hidden) / scale;
			var folder = Fixtures.Folder( "hiz-displaced" );
			string Surface( string name, string displace )
			{
				var path = Path.Combine( folder, $"{name.ToLowerInvariant()}.shader" );
				File.WriteAllText( path, $"import sbox.surface.v1;\npublic struct {name} : ISurface\n{{\n"
					+ "\t[AlphaTest] bool Clip;\n"
					+ (displace is null ? "" : $"\tpublic float3 Displace( VertexSurfaceInput v ) {{ return v.Position + {displace}; }}\n")
					+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o )\n\t{\n\t\to.Albedo = float3( 0.3, 0.7, 0.4 );\n"
					+ "\t\to.Opacity = 1.0;\n\t}\n}\n" );
				return path;
			}

			var invariant = System.Globalization.CultureInfo.InvariantCulture;
			var shift = backend.Surfaces.CreateMaterial( Surface( "Shift", string.Format( invariant, "float3( {0}, {1}, {2} )", offset.x, offset.y, offset.z ) ), null, new Dictionary<string, float[]> { ["Clip"] = [1] } );
			var plain = backend.Surfaces.CreateMaterial( Surface( "Clip", null ), null, new Dictionary<string, float[]> { ["Clip"] = [1] } );
			var errors = new List<string>();
			var reported = backend.Surfaces.Error;
			backend.Surfaces.Error = errors.Add;
			try
			{
				Assert.IsNotNull( backend.Surfaces.Compile( Path.Combine( folder, "shift.shader" ) ), $"the displacing surface compiles: {string.Join( "; ", errors )}" );
				Assert.IsNotNull( backend.Surfaces.Compile( Path.Combine( folder, "clip.shader" ) ), $"the other compiles: {string.Join( "; ", errors )}" );
			}
			finally
			{
				backend.Surfaces.Error = reported;
			}
			var draw = Largest( model ) with { Material = shift, ShadowFastPath = false };

			// Where its vertices start, behind the large trashcan; fine: and where they're drawn, so only its meshlets lie
			var at = new Transform( Hidden, Rotation.Identity, scale );
			var bounds = model.Bounds.Transform( at );
			if ( fine ) bounds = bounds.AddBBox( model.Bounds.Transform( new Transform( Shown, Rotation.Identity, scale ) ) );

			var (without, with, counts) = appear( () => [
				Aggregate( model, draw, [(at, bounds)] ),
				Aggregate( model, draw with { Material = plain }, [(new Transform( Hidden + new Vector3( 0, 60, 0 ), Rotation.Identity, scale ), default)] )] );
			Assert.IsTrue( shift is SurfaceMaterial { Program: { Displaces: true, Stale: false } }, "the displacing surface displaces" );
			Assert.AreEqual( (1L, 1L), (counts.Candidates, counts.Occluded), "only the undisplaced one is a candidate, and it's culled" );
			Assert.IsTrue( GpuDrivenTests.Same( without, with, roundingError: 1f / 2048 ), $"and the displaced one draws in view from the frame it appears, as without Hi-Z ({GpuDrivenTests.Differences( without, with )})" );
		} );
	}

	/// <summary>An RGBA16F frame as 8-bit RGBA, to look at.</summary>
	static byte[] Rgba8( byte[] frame )
	{
		var rgba = new byte[frame.Length / 2];
		for ( int i = 0; i < rgba.Length; i++ ) rgba[i] = (byte)Math.Clamp( (float)BitConverter.ToHalf( frame, i * 2 ) * 255, 0, 255 );
		return rgba;
	}

	/// <summary>
	/// The opt-out turned on and back off on the same object, culled for frames from a resident plan the calls reused: an aggregate, a
	/// resident mesh, or an instanced object's placements (the bridge's <c>SceneModelInstances</c>). Its next frames draw it as
	/// without Hi-Z, and turned on again it's culled again once it's out of sight and back.
	/// </summary>
	[TestMethod]
	[DataRow( "aggregate" )]
	[DataRow( "mesh" )]
	[DataRow( "instanced" )]
	public void OptingOutTakesEffectOnTheSameObject( string kind )
	{
		Scene( residentCull: false, meshlets: false, ( backend, model, appear ) =>
		{
			var material = backend.CreateMaterial( "Hi-Z liar", new Color( 0.3f, 0.7f, 0.4f ) );
			var draw = Largest( model ) with { Material = material, ShadowFastPath = true };
			var scale = Scale( model, 60 );
			var bounds = model.Bounds;
			var offset = (Hidden - Shown) / scale;
			var lying = new RenderMesh( model.Geometry, new BBox( bounds.Mins + offset, bounds.Maxs + offset ), [[draw]] );
			RenderObject liar;
			Action<bool> occlusionCulling;
			switch ( kind )
			{
				case "aggregate":
					var aggregate = Aggregate( model, draw, [(new Transform( Shown, Rotation.Identity, scale ), model.Bounds.Transform( new Transform( Hidden, Rotation.Identity, scale ) ))] );
					(liar, occlusionCulling) = (aggregate, on => aggregate.OcclusionCulling = on);
					break;
				case "mesh":
					var mesh = new MeshObject( lying, new Transform( Shown, Rotation.Identity, scale ) ) { IsStatic = true };
					(liar, occlusionCulling) = (mesh, on => mesh.OcclusionCulling = on);
					break;
				default:
					var instances = new InstancedMeshObject { Mesh = lying, IsStatic = true };
					instances.SetInstances( [new Transform( Shown, Rotation.Identity, scale )], default );
					(liar, occlusionCulling) = (instances, on => instances.OcclusionCulling = on);
					break;
			}

			// Drawn once without Hi-Z (its records made), then Hi-Z's history has the large trashcan alone; the liar appears, is
			// culled, and stays culled from reused plans
			var world = sceneWorld;
			world.Add( liar );
			for ( int i = 0; i < 4; i++ ) sceneFrame( false );
			world.Remove( liar );
			for ( int i = 0; i < 4; i++ ) sceneFrame( true );
			var empty = sceneFrame( true );
			world.Add( liar );
			for ( int i = 0; i < 3; i++ ) sceneFrame( true );
			var hits = backend.GpuDrivenPlanHits;
			var culled = sceneFrame( true );
			Assert.IsTrue( backend.GpuDrivenPlanHits > hits, "a call drew from a reused plan" );
			Assert.IsTrue( GpuDrivenTests.Same( empty, culled, roundingError: 1f / 2048 ), $"the liar is culled ({GpuDrivenTests.Differences( empty, culled )}; else this test shows nothing)" );

			// Opted out: drawn from the first frame after, as without Hi-Z
			occlusionCulling( false );
			var shown = sceneFrame( true );
			var without = sceneFrame( false );
			Assert.IsFalse( GpuDrivenTests.Same( empty, without, roundingError: 1f / 2048 ), "the liar is in view" );
			Assert.IsTrue( GpuDrivenTests.Same( without, shown, roundingError: 1f / 2048 ), $"opted out, it draws from the first frame ({GpuDrivenTests.Differences( without, shown )})" );

			// Opted in again on the same object, with its visibility history gone (out of the world while Hi-Z frames ran): culled again
			world.Remove( liar );
			for ( int i = 0; i < 4; i++ ) sceneFrame( true );
			occlusionCulling( true );
			world.Add( liar );
			var again = sceneFrame( true );
			Assert.IsTrue( GpuDrivenTests.Same( empty, again, roundingError: 1f / 2048 ), $"opted in again, it's culled ({GpuDrivenTests.Differences( empty, again )})" );
			world.Remove( liar );
		} );
	}

	/// <summary>
	/// A depth clear the ids prepass records (its first raster scope's) counts against the Hi-Z built from that depth
	/// (<see cref="BackendTexture.DepthClears"/>), as a context's own clears do: each two-phase frame clears its view's depth
	/// once, through the prepass, so a later call can't reuse a Hi-Z of what the clear erased.
	/// </summary>
	[TestMethod]
	public void PrepassDepthClearsCountAgainstTheHiZ()
	{
		Scene( residentCull: false, meshlets: false, ( backend, model, appear ) =>
		{
			var depth = (BackendTexture)sceneTarget.Depth;
			for ( int i = 0; i < 3; i++ ) sceneFrame( true );
			var calls = backend.HiZCalls;
			var before = depth.DepthClears;
			for ( int i = 0; i < 4; i++ ) sceneFrame( true );
			Assert.IsTrue( backend.HiZCalls > calls, "the frames went two-phase" );
			Assert.IsTrue( depth.DepthClears - before >= 4, $"each frame's clear was counted ({depth.DepthClears - before} in 4 frames)" );
		} );
	}

	ViewTarget sceneTarget;
	RenderWorld sceneWorld;
	Func<bool, byte[]> sceneFrame;

	static float Scale( RenderMesh model, float size ) => size / MathF.Max( MathF.Max( model.Bounds.Size.x, model.Bounds.Size.y ), 1 );

	static RenderMesh.Draw Largest( RenderMesh model ) => model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount );

	/// <summary>An aggregate of <paramref name="model"/>'s <paramref name="draw"/>, a fragment per placement with the bounds given (default: its model's there).</summary>
	static AggregateObject Aggregate( RenderMesh model, RenderMesh.Draw draw, (Transform At, BBox Bounds)[] placed )
	{
		var baseVertex = ((IBackendGeometry)model.Geometry).For( draw.Mesh, draw.DrawCall ).BaseVertex;
		var fragments = placed.Select( ( p, i ) =>
		{
			var bounds = p.Bounds.Size == Vector3.Zero ? model.Bounds.Transform( p.At ) : p.Bounds;
			return new AggregateObject.FragmentDraw
			{
				Transform = Matrix3x4.From( p.At ),
				BoundsMin = bounds.Mins,
				BoundsMax = bounds.Maxs,
				DrawTint = Vector3.One,
				Args = new GpuBuffer.IndirectDrawIndexedArguments { IndexCount = (uint)draw.IndexCount, InstanceCount = 1, FirstIndex = (uint)draw.StartIndex, BaseVertex = baseVertex, FirstInstance = (uint)i },
			};
		} ).ToArray();
		return new AggregateObject( new RenderMesh( model.Geometry, model.Bounds, [[draw]] ), fragments ) { IsStatic = true };
	}

	delegate (byte[] Without, byte[] With, (long Candidates, long Occluded, long OccludedIndices) Counts) Appear( Func<RenderObject[]> make );

	/// <summary>
	/// A large trashcan in view; <paramref name="check"/> is handed the trashcan model and an appearance: objects made afresh
	/// drawn without Hi-Z, then (once frames with Hi-Z have the large one's depth in their first phase) made afresh again and
	/// drawn with it from the frame they appear, two frames on; and the counts of the frame they appeared. Each is taken out after.
	/// </summary>
	void Scene( bool residentCull, bool meshlets, Action<BackendDevice, RenderMesh, Appear> check )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) Borealis.Backend.Meshlets.MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );

		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResidentCull = residentCull, Meshlets = meshlets, HiZMinFragments = 0, HiZAlways = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.HiZShader is null ) Assert.Inconclusive( "borealis_hiz_cs isn't built, or pass modules are off" );
		var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
		if ( can is null ) Missing.Content( "models/citizen_props/trashcan01.vmdl isn't built" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 4, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Hi-Z exemption test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var wallDraw = Largest( can ) with { Material = backend.CreateMaterial( "Hi-Z wall", new Color( 0.7f, 0.6f, 0.5f ) ), ShadowFastPath = true };
			world.Add( Aggregate( can, wallDraw, [(new Transform( Vector3.Zero, Rotation.Identity, Scale( can, 600 ) ), default)] ) );

			var view = new RenderView { Name = "Hi-Z exemption test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -1200, 0, 120 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.02f ) );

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

			(sceneTarget, sceneFrame, sceneWorld) = (target, Frame, world);
			var appearances = 0;
			(byte[], byte[], (long, long, long)) Appearance( Func<RenderObject[]> make )
			{
				// Without Hi-Z, the meshlets built and published
				var objects = make();
				foreach ( var obj in objects ) world.Add( obj );
				for ( int i = 0; i < 300 && (i < 4 || backend.MeshletStore is { Pending: > 0 }); i++ )
				{
					Frame( false );
					if ( backend.MeshletStore is { Pending: > 0 } ) Thread.Sleep( 10 );
				}

				var without = Frame( false );
				foreach ( var obj in objects ) world.Remove( obj );

				// With: the large trashcan alone until it's in the first phase, then the objects appear
				byte[] empty = null;
				for ( int i = 0; i < 4; i++ ) empty = Frame( true );
				objects = make();
				foreach ( var obj in objects ) world.Add( obj );
				var with = Frame( true );
				var (candidates, occluded) = backend.HiZCounts();
				var counts = (candidates, occluded, backend.HiZIndices().Occluded);
				var later = Frame( true );
				foreach ( var obj in objects ) world.Remove( obj );
				Assert.IsTrue( GpuDrivenTests.Same( with, later, roundingError: 1f / 2048 ), $"the frame they appear in is the frame after it ({GpuDrivenTests.Differences( with, later )})" );
				if ( Environment.GetEnvironmentVariable( "BOREALIS_HIZ_TEST_DUMP" ) is { Length: > 0 } dump )
				{
					foreach ( var (frame, name) in new[] { (empty, "empty"), (without, "without"), (with, "with") } ) Save( Rgba8( frame ), Width, Height, $"{dump}-{appearances}-{name}" );
				}

				appearances++;
				Assert.IsFalse( GpuDrivenTests.Same( empty, without, roundingError: 1f / 2048 ), "what appears is in view" );
				return (without, with, counts);
			}

			check( backend, can, Appearance );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
