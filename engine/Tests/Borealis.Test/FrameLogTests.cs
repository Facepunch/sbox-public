using Borealis;
using Borealis.Gpu;
using BorealisTests.Headless;
using System.Collections.Generic;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// What whole frames submit, read from the headless device's log: the order passes draw in, and how work crosses between
/// the graphics and async compute queues.
/// </summary>
// Some turn the device's async compute queue on, which every render system reads
[TestClass]
[DoNotParallelize]
public class FrameLogTests
{
	static HeadlessDevice Device => HeadlessRenderHost.Headless;

	/// <summary>
	/// A row of boxes that can draw, all of one opaque material.
	/// </summary>
	static RenderWorld Boxes( GpuMaterial material, int count )
	{
		var mesh = new RenderMesh( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
		var world = new RenderWorld();
		for ( int i = 0; i < count; i++ )
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 30, i * 3 - count, 0 ) ) ) );
		return world;
	}

	static FrameCapture Render( RenderSystem system, RenderWorld world, ViewTarget target, IRenderStages stages = null )
	{
		using var frame = Device.Capture();
		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target, stages );
		return frame;
	}

	/// <summary>A camera with an effect that runs early on the async compute queue, as ambient occlusion does.</summary>
	sealed class EarlyComputeStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasEarlyPostProcess( RenderStage stage, StageQueue queue ) => stage == RenderStage.AfterDepthPrepass && queue == StageQueue.AsyncCompute;
	}

	/// <summary>
	/// The prepass lays down depth for every opaque mesh before forward shading draws any, against that same depth. Without
	/// it, forward draws everything itself.
	/// </summary>
	[TestMethod]
	public void DepthPrepassDrawsBeforeForward()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		var commands = Render( system, world, target ).Commands.ToList();
		var prepass = commands.Where( c => c.IsDraw && c.In( "Depth Prepass" ) ).ToList();
		var forward = commands.Where( c => c.IsDraw && c.In( "Opaque Forward" ) ).ToList();

		Assert.AreEqual( 3, prepass.Sum( c => c.Count ), "every box's depth" );
		Assert.AreNotEqual( 0, forward.Count );
		Assert.IsTrue( commands.IndexOf( prepass[^1] ) < commands.IndexOf( forward[0] ), "depth is laid down before anything shades" );
		Assert.IsTrue( prepass.All( c => c.Texture is null && c.Depth == target.Depth ), "the prepass writes only depth" );
		Assert.IsTrue( forward.All( c => c.Texture == target.Color && c.Depth == target.Depth ), "forward tests against the prepass's depth" );
		Assert.IsTrue( prepass.Concat( forward ).All( c => c.Material == material ) );

		system.DepthPrepass = false;
		commands = Render( system, world, target ).Commands.ToList();
		Assert.IsFalse( commands.Any( c => c.IsDraw && c.In( "Depth Prepass" ) ) );
		Assert.AreEqual( 3, commands.Where( c => c.Op == GpuOp.Draw && c.In( "Opaque Forward" ) ).Sum( c => c.Count ), "forward draws every box itself" );
	}

	/// <summary>A camera with command lists after the prepass (GAMMA's mirror glass), or without; it keeps the stage's targets.</summary>
	sealed class CommandListStages( bool draws ) : IRenderStages
	{
		public GpuTexture Color, Depth;

		public void Render( RenderStage stage, in StageTarget target )
		{
			if ( stage != RenderStage.AfterDepthPrepass ) return;
			(Color, Depth) = (target.Color, target.Depth);
		}

		public bool DrawsAt( RenderStage stage ) => draws && stage == RenderStage.AfterDepthPrepass;
	}

	/// <summary>
	/// A camera's command lists after the prepass draw into the frame's colour and depth, as native's hook does: the frame
	/// clears colour before that stage and the opaque pass keeps what it drew. Without them the stage has depth alone and
	/// the opaque pass clears colour. Either way colour is cleared once.
	/// </summary>
	[TestMethod]
	public void CommandListsAfterThePrepassDrawIntoColour()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		foreach ( var draws in new[] { true, false } )
		{
			var stages = new CommandListStages( draws );
			var commands = Render( system, world, target, stages ).Commands.ToList();
			var clears = commands.Where( c => c.Op == GpuOp.Clear && c.Texture == target.Color ).ToList();
			var forward = commands.First( c => c.IsDraw && c.In( "Opaque Forward" ) );

			Assert.AreEqual( 1, clears.Count, $"colour cleared once (command lists {draws})" );
			Assert.IsTrue( commands.IndexOf( clears[0] ) < commands.IndexOf( forward ), "before the opaque pass draws" );
			Assert.AreSame( target.Depth, stages.Depth, "the stage draws against the prepass's depth" );
			if ( draws )
			{
				Assert.AreSame( target.Color, stages.Color, "command lists after the prepass draw into colour" );
				Assert.IsFalse( clears[0].In( "Opaque Forward" ), "cleared before the stage, not by the opaque pass" );
			}
			else
			{
				Assert.IsNull( stages.Color, "without command lists the stage has depth alone" );
			}
		}
	}

	/// <summary>
	/// The view set (<c>g_viewSet</c>) is written once a frame, once everything it's filled from is set and before the
	/// light culling reads it: shaders built against it see the frame's lights, decals, clusters, sun, fog and shadows.
	/// </summary>
	[TestMethod]
	public void ViewSetIsWrittenOnceBeforeLightCulling()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		var commands = Render( system, world, target ).Commands.ToList();
		var writes = commands.Where( c => c.Op == GpuOp.WriteViewSet ).ToList();
		Assert.AreEqual( 1, writes.Count, "once a frame" );

		var culling = Device.MaterialFromShader( "shaders/passes/lighting/clustered_light_culling_cs.shader" );
		var dispatch = commands.FindIndex( c => c.Op == GpuOp.Dispatch && c.Material == culling );
		Assert.IsTrue( dispatch >= 0, "the light culling ran" );
		Assert.IsTrue( commands.IndexOf( writes[0] ) < dispatch, "written before the culling reads it" );
		Assert.IsTrue( commands.IndexOf( writes[0] ) < commands.FindIndex( c => c.IsDraw ), "written before anything draws" );

		var filled = (HeadlessParameters)writes[0].Parameters;
		foreach ( var name in new[] { "PerViewConstantBufferVR_t", "ViewLightingConfigV2", "DirectionalLightCB", "ClusteredLightingConstants", "FogConstants",
			"BinnedLightBufferV2", "BinnedEnvMapBuffer", "DecalsBuffer", "DecalsExtraDataBuffer", "ProjectedShadows", "ProjectedCubeShadows",
			"ClusterItemCounts", "ClusterItemIndices" } )
		{
			Assert.IsNotNull( filled.Get( name ), $"{name} is set when the view set is filled from it" );
		}

		// Every frame writes its own
		commands = Render( system, world, target ).Commands.ToList();
		Assert.AreEqual( 1, commands.Count( c => c.Op == GpuOp.WriteViewSet ) );
	}

	/// <summary>
	/// Vertex shaders read the cluster lists and the lights and probes they index (a vertex-lit draw's ambient walks them):
	/// the culling's barriers cover that stage on both sides of its dispatch (waiting for last frame's vertex reads before it
	/// writes, and making its writes visible to them after), and the light and probe uploads are made visible to it too.
	/// </summary>
	[TestMethod]
	public void LightCullingBarriersCoverVertexShaders()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 40, 0, 0 ) ) ) { Radius = 50, CastShadows = false } );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		var commands = Render( system, world, target ).Commands.ToList();
		var culling = Device.MaterialFromShader( "shaders/passes/lighting/clustered_light_culling_cs.shader" );
		var dispatch = commands.FindIndex( c => c.Op == GpuOp.Dispatch && c.Material == culling );
		Assert.IsTrue( dispatch >= 0, "the light culling ran" );

		var set = (HeadlessParameters)commands.Single( c => c.Op == GpuOp.WriteViewSet ).Parameters;
		List<GpuCommand> Barriers( string name ) => commands.Where( c => c.Op == GpuOp.BufferBarrier && c.Buffer is not null && ReferenceEquals( c.Buffer, set.Get( name ) ) ).ToList();
		foreach ( var name in new[] { "ClusterItemCounts", "ClusterItemIndices" } )
		{
			var barriers = Barriers( name );
			Assert.IsTrue( barriers.Any( b => commands.IndexOf( b ) < dispatch && b.SrcStage.HasFlag( GpuStage.PreRasterizationShaders ) ), $"{name}: last frame's vertex reads waited for before the culling writes ({string.Join( "; ", barriers )})" );
			Assert.IsTrue( barriers.Any( b => commands.IndexOf( b ) > dispatch && b.DstStage.HasFlag( GpuStage.PreRasterizationShaders ) && b.DstAccess.HasFlag( GpuAccess.ShaderRead ) ), $"{name}: the culling's writes visible to vertex shaders ({string.Join( "; ", barriers )})" );
		}

		foreach ( var name in new[] { "BinnedLightBufferV2", "BinnedEnvMapBuffer" } )
		{
			var barriers = Barriers( name );
			Assert.IsTrue( barriers.Any( b => b.DstStage.HasFlag( GpuStage.PreRasterizationShaders ) && b.DstAccess.HasFlag( GpuAccess.ShaderRead ) ), $"{name}: its upload visible to vertex shaders ({string.Join( "; ", barriers )})" );
		}
	}

	/// <summary>
	/// The cluster index list holds as many slots per cluster as the view's lights, envmaps and decals need, rounded up to a
	/// power of two, rather than every type's maximum: an empty view binds next to nothing, and it grows with the lights.
	/// </summary>
	[TestMethod]
	public void ClusterIndicesAreSizedByTheViewsItems()
	{
		const int clusters = 24 * 16 * 48;
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		var indices = ClusterIndices( Render( system, world, target ) );
		Assert.AreEqual( 1, indices.ElementCount, "no lights, envmaps or decals: a buffer of one" );

		for ( int i = 0; i < 3; i++ )
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 40, i * 10, 0 ) ) ) { Radius = 50, CastShadows = false } );

		var grown = ClusterIndices( Render( system, world, target ) );
		Assert.AreEqual( clusters * 4, grown.ElementCount, "three lights take four slots a cluster, not every type's maximum" );

		// Steady while the items fit
		Assert.AreSame( grown, ClusterIndices( Render( system, world, target ) ) );
	}

	static GpuBuffer ClusterIndices( FrameCapture frame )
	{
		var write = frame.Commands.Single( c => c.Op == GpuOp.WriteViewSet );
		return (GpuBuffer)((HeadlessParameters)write.Parameters).Get( "ClusterItemIndices" );
	}

	/// <summary>
	/// With an async compute queue, a camera's early compute effect runs on it: graphics makes depth readable by compute and
	/// signals, the compute queue waits for that, and a later graphics submission waits for the compute queue before the
	/// frame ends. The depth chain stays on graphics either way. Without one, the same work stays on graphics and nothing
	/// waits on anything.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void AsyncComputeIsHandedDepthAndJoinedBack( bool asyncCompute )
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		using var _ = Device.WithAsyncCompute( asyncCompute );

		var submissions = Render( system, world, target, new EarlyComputeStages() ).Submissions;
		var hiZ = submissions.Single( s => s.Commands.Any( c => c.Op == GpuOp.Dispatch && c.In( "Hi-Z Depth Downsample" ) ) );
		var compute = submissions.Where( s => s.AsyncCompute ).ToList();
		Assert.IsFalse( hiZ.AsyncCompute, "the depth chain runs on graphics" );

		if ( !asyncCompute )
		{
			Assert.AreEqual( 0, compute.Count );
			Assert.IsFalse( hiZ.AsyncCompute );
			Assert.IsTrue( submissions.All( s => s.Wait == default && s.Signal == default ), "one queue needs no semaphores" );
			return;
		}

		Assert.AreNotEqual( 0, compute.Count, "the early effect runs on the compute queue" );
		foreach ( var batch in compute )
		{
			var index = IndexOf( submissions, batch );
			Assert.IsFalse( batch.Commands.Any( c => c.IsDraw || c.Op is GpuOp.Bind or GpuOp.Clear ), "compute queues dispatch and barrier, nothing else" );

			// Handed over: the graphics submission it waits for leaves depth readable by compute
			var handOff = submissions.Single( s => s.Signal == batch.Wait );
			Assert.IsTrue( IndexOf( submissions, handOff ) < index );
			Assert.IsFalse( handOff.AsyncCompute );
			var barrier = handOff.Commands.Last( c => c.Op == GpuOp.TextureBarrier && c.Texture == target.Depth );
			Assert.AreEqual( GpuStage.LateFragmentTests, barrier.SrcStage );
			Assert.AreEqual( GpuAccess.DepthStencilAttachmentWrite, barrier.SrcAccess );
			Assert.AreEqual( GpuStage.ComputeShader, barrier.DstStage );
			Assert.AreEqual( GpuAccess.ShaderRead, barrier.DstAccess );
			Assert.AreEqual( TextureLayout.ShaderRead, barrier.Layout );

			// Taken back: graphics waits for it later in the frame
			var joined = submissions.Single( s => s.Wait == batch.Signal );
			Assert.IsTrue( IndexOf( submissions, joined ) > index );
			Assert.IsFalse( joined.AsyncCompute );
		}
	}

	static int IndexOf( IReadOnlyList<GpuSubmission> submissions, GpuSubmission submission )
	{
		for ( int i = 0; i < submissions.Count; i++ )
			if ( ReferenceEquals( submissions[i], submission ) ) return i;
		return -1;
	}

	sealed class Pass( string name, GpuMaterial shader, FrameResources reads = FrameResources.None, FrameResources writes = FrameResources.None, bool compute = false ) : RenderLayer( name )
	{
		public override FrameResources Reads( RenderFrame frame ) => reads;
		public override FrameResources Writes => writes;
		public override bool SupportsAsyncCompute => compute;
		public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats ) => rc.Dispatch( shader, 1, 1, 1 );
	}

	/// <summary>
	/// A pass that only makes something for later passes records nothing when no later pass reads it. When one does, it
	/// records first - on the compute queue, with an async one, the reader's submission waiting for it.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void ProducersRecordOnlyForTheirReaders( bool read, bool asyncCompute )
	{
		using var produce = new HeadlessMaterial( "produce", "produce_cs" );
		using var draw = new HeadlessMaterial( "draw", "draw" );
		using var consume = new HeadlessMaterial( "consume", "consume_cs" );
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();
		using var _ = Device.WithAsyncCompute( asyncCompute );

		var layers = new List<RenderLayer>
		{
			new Pass( "producer", produce, writes: FrameResources.QuarterDepth, compute: true ),
			new Pass( "graphics", draw ),
		};
		if ( read ) layers.Add( new Pass( "reader", consume, reads: FrameResources.QuarterDepth ) );
		system.Layers = layers.ToArray();

		var frame = Render( system, new RenderWorld(), target );
		var produced = frame.Submissions.Where( s => s.Commands.Any( c => c.Material == produce ) ).ToList();

		if ( !read )
		{
			Assert.AreEqual( 0, produced.Count, "nothing reads it" );
			Assert.IsTrue( frame.Commands.Any( c => c.Material == draw ), "the rest of the frame still records" );
			Assert.IsFalse( frame.Submissions.Any( s => s.AsyncCompute ) );
			return;
		}

		var producer = produced.Single();
		var reader = frame.Submissions.Single( s => s.Commands.Any( c => c.Material == consume ) );
		Assert.IsTrue( IndexOf( frame.Submissions, producer ) < IndexOf( frame.Submissions, reader ) || producer == reader );
		Assert.AreEqual( asyncCompute, producer.AsyncCompute );
		if ( !asyncCompute )
		{
			var commands = frame.Commands.ToList();
			Assert.IsTrue( commands.FindIndex( c => c.Material == produce ) < commands.FindIndex( c => c.Material == consume ) );
			return;
		}

		Assert.AreNotEqual( default, producer.Signal );
		Assert.AreEqual( producer.Signal, reader.Wait, "the reader waits for what it reads" );
		Assert.IsFalse( reader.AsyncCompute );
	}

	/// <summary>
	/// A camera's attributes reach the frame's parameters each frame, and one the camera stops setting is gone the next frame,
	/// as a native view's attributes are made again every frame.
	/// </summary>
	[TestMethod]
	public void CameraAttributesDontOutliveTheCamerasFrame()
	{
		var tint = new StringToken( "TestCameraTint" );
		var mode = new StringToken( "TestCameraMode" );
		var camera = new HeadlessParameters();
		camera.Set( tint, 0.5f );
		camera.Set( mode, 3 );

		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();
		var world = new RenderWorld();
		var parameters = (HeadlessParameters)system.FrameContext.Attributes;

		void RenderFrame()
		{
			var view = LookingDownX();
			view.CameraAttributes = camera;
			using var _ = Device.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
		}

		RenderFrame();
		Assert.AreEqual( 0.5f, parameters.Get( tint ) );
		Assert.AreEqual( 3, parameters.Get( mode ) );

		camera.Clear();
		camera.Set( mode, 4 );
		RenderFrame();
		Assert.IsNull( parameters.Get( tint ), "the camera stopped setting it" );
		Assert.AreEqual( 4, parameters.Get( mode ) );
	}

	/// <summary>
	/// A view's own attributes (a planar reflection the host published for it) go over its camera's, and a reflection view
	/// tells its shaders it is one, over the camera's attributes too.
	/// </summary>
	[TestMethod]
	public void ViewAttributesGoOverTheCamerasAndReflectionsSaySo()
	{
		var planar = new StringToken( "HasPlanarReflection" );
		var reflection = new StringToken( "IsReflection" );
		var normals = new StringToken( "NeedsDepthNormals" );
		var camera = new HeadlessParameters();
		camera.Set( planar, true );
		camera.Set( normals, true );
		var own = new HeadlessParameters();
		own.Set( planar, false );

		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();
		var world = new RenderWorld();
		var parameters = (HeadlessParameters)system.FrameContext.Attributes;

		void RenderFrame( bool isReflection )
		{
			var view = LookingDownX();
			view.CameraAttributes = camera;
			view.ViewAttributes = own;
			view.Reflection = isReflection;
			using var _ = Device.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
		}

		RenderFrame( false );
		Assert.AreEqual( false, parameters.Get( planar ), "the view's own over the camera's" );
		Assert.AreEqual( true, parameters.Get( normals ) );
		Assert.IsNull( parameters.Get( reflection ) );

		RenderFrame( true );
		Assert.AreEqual( true, parameters.Get( reflection ) );
		Assert.AreEqual( false, parameters.Get( normals ), "nothing in a reflection reads prepass normals" );
	}

	/// <summary>A camera with ambient occlusion (early, on async compute) and screen-space reflections.</summary>
	sealed class EffectStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasEarlyPostProcess( RenderStage stage, StageQueue queue ) => stage == RenderStage.AfterDepthPrepass;
		public bool HasScreenSpaceReflections => true;
	}

	/// <summary>
	/// A view without camera stages (a child view: a planar reflection, a capture, a tool view) rendered right after a camera
	/// with ambient occlusion and screen-space reflections tells its shaders to read neither: the frame's pipeline textures
	/// are the device's and only a camera's first stage starts them, so they still name the camera's results. The camera's
	/// own frame reads them; the next camera frame again too.
	/// </summary>
	[TestMethod]
	public void ViewsWithoutStagesReadNoOtherCamerasScreenSpaceEffects()
	{
		var disable = new StringToken( "DisableScreenSpaceEffects" );
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material, 3 );
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var childTarget = ViewTarget.Create( new Vector2Int( 32, 32 ) );
		using var system = new RenderSystem();
		using var child = new RenderSystem();
		var stages = new EffectStages();

		Render( system, world, target, stages );
		Assert.AreEqual( false, ((HeadlessParameters)system.FrameContext.Attributes).Get( disable ), "the camera reads its own" );

		Render( child, world, childTarget );
		Assert.AreEqual( true, ((HeadlessParameters)child.FrameContext.Attributes).Get( disable ), "a child view of its own reads none" );

		Render( system, world, target );
		Assert.AreEqual( true, ((HeadlessParameters)system.FrameContext.Attributes).Get( disable ), "nor does the camera's system drawing a view without stages" );

		Render( system, world, target, stages );
		Assert.AreEqual( false, ((HeadlessParameters)system.FrameContext.Attributes).Get( disable ), "the camera's next frame reads its own again" );
	}

	/// <summary>A camera drawing at every stage, clearing the stage's target so its draws show in the frame's log.</summary>
	sealed class DrawingStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) => target.Context.Clear( Color.Red, clearColor: true, clearDepth: false );
	}

	/// <summary>
	/// A camera's AfterTransparent and AfterViewmodel stages draw once each, inside the scene's frame, after the world's
	/// translucency and the opaque viewmodels and before the translucent viewmodels (<c>AddLayersToView</c>'s order). Each
	/// layer compared draws, so none passes by being missing.
	/// </summary>
	[TestMethod]
	public void TransparentAndViewmodelStagesDrawBeforeTranslucentViewmodels()
	{
		using var opaque = new HeadlessMaterial( "gun", "complex" );
		using var glass = new HeadlessMaterial( "scope", "glass" ) { Translucent = true };
		RenderMesh Mesh( HeadlessMaterial material, bool translucent )
			=> new( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material, Translucent: translucent )]] );

		var world = new RenderWorld();
		world.Add( new MeshObject( Mesh( opaque, false ), new Transform( new Vector3( 20, 0, 0 ) ) ) { Overlay = true } );
		world.Add( new MeshObject( Mesh( glass, true ), new Transform( new Vector3( 30, 0, 0 ) ) ) { Overlay = true } );
		world.Add( new MeshObject( Mesh( glass, true ), new Transform( new Vector3( 40, 5, 0 ) ) ) );
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();

		var commands = Render( system, world, target, new DrawingStages() ).Commands.ToList();
		int Stage( string scope )
		{
			var drawn = commands.Where( c => c.Op == GpuOp.Clear && c.In( scope ) ).ToList();
			Assert.AreEqual( 1, drawn.Count, $"{scope} draws once" );
			return commands.IndexOf( drawn[0] );
		}

		var transparent = Stage( "Managed: AfterTransparent" );
		var viewmodel = Stage( "Managed: AfterViewModel" );
		int First( string scope )
		{
			var index = commands.FindIndex( c => c.IsDraw && c.In( scope ) );
			Assert.IsTrue( index >= 0, $"{scope} draws" );
			return index;
		}

		int Last( string scope )
		{
			var index = commands.FindLastIndex( c => c.IsDraw && c.In( scope ) );
			Assert.IsTrue( index >= 0, $"{scope} draws" );
			return index;
		}

		Assert.IsTrue( Last( "Translucent Forward" ) < transparent, "after the world's translucency" );
		Assert.IsTrue( Last( "GameOverlay" ) < transparent, "after the opaque viewmodel" );
		Assert.IsTrue( transparent < viewmodel );
		Assert.IsTrue( viewmodel < First( "GameOverlay Translucent" ), "before the translucent viewmodel" );
	}

	/// <summary>An object posed where it stands, its two bones at its transform: skinned, as one nothing poses isn't.</summary>
	static MeshObject Posed( MeshObject obj )
	{
		obj.SetBones( [obj.Transform, obj.Transform] );
		return obj;
	}

	/// <summary>
	/// Many skinned objects are skinned on a context a worker records, submitted right after the frame's setup context and
	/// before anything draws; recording serially, the setup context skins them itself, before the draws it records too.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void SkinningIsSubmittedBeforeAnythingDraws( bool parallel )
	{
		// Skinned as TestSkinnedMesh, with geometry to skin: a model each, so they draw apart, as many as make the frame record
		// in parallel
		var skinned = TestSkinnedMesh( 2 );
		var world = new RenderWorld();
		for ( int i = 0; i < 80; i++ )
		{
			var mesh = new RenderMesh( new HeadlessMesh( $"body {i}" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null )]] );
			mesh.SetSkinning( [skinned.SkinFor( 0 )], skinned.BindPose );
			world.Add( Posed( new MeshObject( mesh, new Transform( new Vector3( 60, i % 40 * 3 - 60, i / 40 * 3 ) ) ) ) );
		}

		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem { ParallelRecording = parallel };

		var submissions = Render( system, world, target ).Submissions;
		var skinning = submissions.Single( s => s.Commands.Any( c => c.Op == GpuOp.DispatchSkinning ) );
		Assert.AreEqual( 80, skinning.Commands.Where( c => c.Op == GpuOp.DispatchSkinning ).Sum( c => c.Count ), "every object's mesh" );

		// In submission order, every dispatch before the first draw
		var commands = submissions.SelectMany( s => s.Commands ).ToList();
		Assert.IsTrue( commands.FindLastIndex( c => c.Op == GpuOp.DispatchSkinning ) < commands.FindIndex( c => c.IsDraw ), "skinned before anything draws" );
		Assert.AreEqual( parallel ? 1 : 0, IndexOf( submissions, skinning ), parallel ? "right after the setup context" : "in the setup context" );
	}

	/// <summary>
	/// A few skinned objects in a frame that records in parallel (a dressed citizen's meshes among the world's) are skinned on
	/// a worker's context too, not on the setup thread.
	/// </summary>
	[TestMethod]
	public void AFewSkinnedObjectsAreSkinnedOnAWorker()
	{
		var skinned = TestSkinnedMesh( 2 );
		var world = new RenderWorld();
		for ( int i = 0; i < 4; i++ )
		{
			var mesh = new RenderMesh( new HeadlessMesh( $"clothing {i}" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null )]] );
			mesh.SetSkinning( [skinned.SkinFor( 0 )], skinned.BindPose );
			world.Add( Posed( new MeshObject( mesh, new Transform( new Vector3( 60, i * 3, 0 ) ) ) ) );
		}

		// The rest of the world: enough draws apart to record in parallel
		for ( int i = 0; i < 120; i++ )
		{
			var mesh = new RenderMesh( new HeadlessMesh( $"prop {i}" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null )]] );
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 70, i % 40 * 3 - 60, i / 40 * 3 ) ) ) );
		}

		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem { ParallelRecording = true };

		var submissions = Render( system, world, target ).Submissions;
		var skinning = submissions.Single( s => s.Commands.Any( c => c.Op == GpuOp.DispatchSkinning ) );
		Assert.AreEqual( 4, skinning.Commands.Where( c => c.Op == GpuOp.DispatchSkinning ).Sum( c => c.Count ), "every skinned mesh" );
		Assert.AreEqual( 1, IndexOf( submissions, skinning ), "on the worker's context, right after the setup context" );
	}
}
