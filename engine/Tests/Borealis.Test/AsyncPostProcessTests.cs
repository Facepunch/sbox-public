using Borealis;
using Borealis.Gpu;
using System;
using static BorealisTests.TestScenes;

namespace BorealisTests;

[TestClass]
[DoNotParallelize]
public class AsyncPostProcessTests
{
	sealed class Stages( bool reflections ) : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasEarlyPostProcess( RenderStage stage, StageQueue queue ) => stage == RenderStage.AfterDepthPrepass
			&& (queue == StageQueue.AsyncCompute || reflections);
	}

	[TestMethod]
	[DataRow( true, true, true, true, 1, 80 )]
	[DataRow( false, true, true, true, 1, 80 )]
	[DataRow( true, false, true, true, 0, 80 )]
	[DataRow( true, true, false, true, 0, 80 )]
	[DataRow( true, true, true, false, 0, 80 )]
	[DataRow( true, true, true, true, 1, 1 )]
	[DataRow( false, true, true, true, 1, 1 )]
	[DataRow( true, false, true, true, 0, 1 )]
	public void WaitsForDepthBeforeReflectionsAndAllComputeBeforeNormalHooks( bool reflections, bool enabled, bool parallel, bool supported, int computeSegments, int objects )
	{
		using ( HeadlessRenderHost.Headless.WithAsyncCompute( supported ) )
		{
			var world = new RenderWorld();
			for ( int i = 0; i < objects; i++ )
				world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 30, 0, 0 ) ) ) );

			using var system = new RenderSystem();
			CollectAndPrepare( system, world, LookingDownX() );
			system.Frame.Stages = new Stages( reflections );
			using var recorder = new FrameRecorder();
			recorder.Plan( system.Frame, parallel, enabled );
			var plan = recorder.Snapshot( "test" );
			Assert.AreEqual( computeSegments, plan.Segments.Count( s => s.Async ) );
			if ( objects == 1 ) Assert.IsFalse( recorder.Parallel, "GPU overlap must not require CPU worker recording" );
			if ( computeSegments > 0 ) Assert.IsTrue( recorder.SeparateContexts );
			var waits = Enumerable.Range( 0, plan.Segments.Count ).Select( i => recorder.DependenciesOf( i ).WaitFor ).Where( i => i >= 0 ).ToArray();
			Assert.AreEqual( computeSegments, waits.Length );
			Assert.AreEqual( waits.Length, waits.Distinct().Count(), "a binary semaphore must never have two consumers" );
			Assert.IsTrue( waits.All( i => plan.Segments[i].Async ) );

			// The depth chain stays on graphics, and AO overlaps the early graphics effect that reads it
			if ( reflections && computeSegments > 0 )
			{
				var layers = plan.Frames[0].Layers;
				var depth = layers.Single( l => l.Name == "Hi-Z Depth Downsample" ).Segment;
				var ao = layers.Single( l => l.Name.EndsWith( "(async compute)" ) ).Segment;
				var ssr = layers.Single( l => l.Name.EndsWith( "(early graphics)" ) ).Segment;
				var hooks = layers.Single( l => l.Name == "Managed: AfterDepthPrepass" ).Segment;
				Assert.IsTrue( layers.FindIndex( l => l.Name.EndsWith( "(async compute)" ) ) < layers.FindIndex( l => l.Name == "Contact Shadows" ), "AO gets the overlap window before contact shadows" );
				Assert.IsFalse( plan.Segments[depth].Async, "the depth chain runs on graphics" );
				Assert.IsTrue( plan.Segments[ao].Async );
				Assert.AreEqual( -1, recorder.DependenciesOf( ssr ).WaitFor, "SSR waits for nothing on the compute queue" );
				Assert.IsTrue( Enumerable.Range( ssr + 1, hooks - ssr ).Any( i => recorder.DependenciesOf( i ).WaitFor == ao ), "ordinary camera hooks must acquire AO" );
			}

			// Reusing a recorder after an async frame must not retain waits or early-effect execution.
			recorder.Plan( system.Frame, parallel: false, asyncCompute: false );
			Assert.IsFalse( recorder.Snapshot( "serial" ).Segments.Any( s => s.Async ) );
		}
	}

	sealed class ReflectingStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool HasScreenSpaceReflections => true;
	}

	/// <summary>
	/// Borealis traces screen-space reflections for a camera that has them on a device whose opaque pass writes surfaces'
	/// normals and roughness: the frame gets a target for them of its colour's size and samples, kept from frame to frame,
	/// which the opaque pass binds beside colour. Switched off (<c>r_ssr_downsample_ratio 0</c>), or on a device that writes
	/// none, a frame has no such target and traces nothing.
	/// </summary>
	[TestMethod]
	public void ScreenSpaceReflectionsTraceWhereTheOpaquePassWritesNormals()
	{
		var world = new RenderWorld();
		world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 30, 0, 0 ) ) ) );

		using var system = new RenderSystem();
		using var target = ViewTarget.Create( new Vector2Int( 64, 32 ), samples: 4 );
		CollectAndPrepare( system, world, LookingDownX() );
		var frame = system.Frame;
		frame.Output = RenderOutput.ForTarget( target );
		frame.Stages = new ReflectingStages();
		var layer = system.Layers.OfType<ScreenSpaceReflectionsLayer>().Single();
		using var recorder = new FrameRecorder();

		bool Traces()
		{
			frame.Normals = layer.NormalsFor( frame );
			recorder.Plan( frame, parallel: false, asyncCompute: false );
			var traces = recorder.Planned.Any( p => p.Layer is ScreenSpaceReflectionsLayer );
			Assert.AreEqual( traces, recorder.Planned.Any( p => p.Layer is ScreenSpaceReflectionsHistoryLayer ) );
			Assert.AreEqual( traces, frame.Normals is not null );
			return traces;
		}

		var device = HeadlessRenderHost.Headless;
		Assert.IsTrue( ScreenSpaceReflectionsLayer.Enabled );
		Assert.IsFalse( Traces(), "a device that writes no normals traces none" );

		device.ForwardNormals = true;
		try
		{
			Assert.IsTrue( Traces() );
			var normals = frame.Normals;
			Assert.AreEqual( (target.Color.Width, target.Color.Height, 4), (normals.Width, normals.Height, normals.Samples) );
			Assert.AreEqual( ScreenSpaceReflectionsLayer.NormalsFormat, normals.Format );
			Assert.IsTrue( Traces() );
			Assert.AreSame( normals, frame.Normals, "kept from frame to frame" );

			using var context = RenderHost.Current.Device.CreateContext();
			Assert.AreSame( normals, frame.Target( context, color: true, final: false, normals: true ).Normals, "the opaque pass binds it" );
			Assert.IsNull( frame.Target( context, color: true, final: false ).Normals, "other passes don't" );

			ScreenSpaceReflectionsLayer.Enabled = false;
			Assert.IsFalse( Traces() );
		}
		finally
		{
			device.ForwardNormals = false;
			ScreenSpaceReflectionsLayer.Enabled = true;
		}
	}

	/// <summary>
	/// A frame whose opaque pass draws nothing (an empty scene) has no surface to reflect in: it neither traces reflections nor
	/// keeps their history, and does both again once something draws. On a device that draws aggregates GPU-driven too, whose
	/// opaque pass has no GPU-driven run with nothing in it.
	/// </summary>
	sealed class DrawingStages( params RenderStage[] drawsAt ) : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
		public bool MayDrawAt( RenderStage stage ) => drawsAt.Contains( stage );
	}

	/// <summary>
	/// The depth chain is built after the depth prepass for what reads it: a frame whose camera stages may draw somewhere
	/// builds it, one whose stages draw nowhere (an editor's empty scene) doesn't, and leaves no chain for what draws after it.
	/// </summary>
	[TestMethod]
	public void TheDepthChainIsBuiltOnlyForStagesThatMayDraw()
	{
		using var target = ViewTarget.Create( new Vector2Int( 64, 32 ), samples: 1 );
		using var recorder = new FrameRecorder();

		bool Builds( IRenderStages stages )
		{
			using var system = new RenderSystem { DepthPrepass = true };
			CollectAndPrepare( system, new RenderWorld(), LookingDownX() );
			var frame = system.Frame;
			frame.Output = RenderOutput.ForTarget( target );
			frame.Stages = stages;
			recorder.Plan( frame, parallel: false, asyncCompute: false );
			return recorder.Planned.Any( p => p.Layer is DepthChainLayer );
		}

		Assert.IsFalse( Builds( new DrawingStages() ), "no stage draws, no chain" );
		Assert.IsTrue( Builds( new DrawingStages( RenderStage.AfterOpaque ) ), "a stage after the prepass may read it" );
		Assert.IsTrue( Builds( new DrawingStages( RenderStage.AfterDepthPrepass ) ), "the prepass's own stage may read it" );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ScreenSpaceReflectionsSkipAFrameWhoseOpaquePassDrawsNothing( bool gpuDriven )
	{
		var device = HeadlessRenderHost.Headless;
		device.ForwardNormals = true;
		device.ResidentAggregates = gpuDriven;
		try
		{
			using var target = ViewTarget.Create( new Vector2Int( 64, 32 ), samples: 1 );
			using var recorder = new FrameRecorder();

			bool Plans( RenderWorld world, out bool history )
			{
				// GPU-driven without the depth prepass's occlusion culling, which keeps views preparing their own aggregates
				using var system = new RenderSystem { DepthPrepass = !gpuDriven };
				CollectAndPrepare( system, world, LookingDownX() );
				var frame = system.Frame;
				frame.Output = RenderOutput.ForTarget( target );
				frame.Stages = new ReflectingStages();
				frame.Normals = system.Layers.OfType<ScreenSpaceReflectionsLayer>().Single().NormalsFor( frame );
				Assert.IsNotNull( frame.Normals );
				recorder.Plan( frame, parallel: false, asyncCompute: false );
				history = recorder.Planned.Any( p => p.Layer is ScreenSpaceReflectionsHistoryLayer );
				return recorder.Planned.Any( p => p.Layer is ScreenSpaceReflectionsLayer );
			}

			Assert.IsFalse( Plans( new RenderWorld(), out var emptyHistory ), "nothing drawn, nothing traced" );
			Assert.IsFalse( emptyHistory );

			// Something drawn, but nothing opaque (a translucent object, as an editor's empty scene draws only its tools' overlays)
			var translucent = new RenderWorld();
			translucent.Add( new MeshObject( TestMesh( true ), new Transform( new Vector3( 30, 0, 0 ) ) ) );
			Assert.IsFalse( Plans( translucent, out var translucentHistory ), "nothing opaque drawn, nothing traced" );
			Assert.IsFalse( translucentHistory );

			var water = new RenderWorld();
			water.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 30, 0, 0 ) ) ) { LayerMatch = LayerMatch.Water } );
			Assert.IsTrue( Plans( water, out var waterHistory ), "water alone contributes opaque normals" );
			Assert.IsTrue( waterHistory );

			var world = new RenderWorld();
			world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 30, 0, 0 ) ) ) );
			Assert.IsTrue( Plans( world, out var history ) );
			Assert.IsTrue( history );
		}
		finally
		{
			device.ForwardNormals = false;
			device.ResidentAggregates = false;
		}
	}
}
