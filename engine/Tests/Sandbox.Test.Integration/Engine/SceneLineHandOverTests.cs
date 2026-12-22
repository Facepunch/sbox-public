using NativeEngine;
using Sandbox.Rendering;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class SceneLineHandOverTests
{
	[TestMethod]
	[DataRow( SceneLineObject.FaceMode.Normal )]
	[DataRow( SceneLineObject.FaceMode.Cylinder )]
	[DataRow( SceneLineObject.FaceMode.Camera )]
	public void OnlyTheDispatchedPointsCanBeReused( SceneLineObject.FaceMode face )
	{
		ThreadSafe.MarkMainThread();
		var overlapping = RenderSync.Overlapping;
		var world = new SceneWorld();
		try
		{
			var line = new SceneLineObject( world ) { Face = face };
			void Record( int count )
			{
				line.StartLine();
				for ( int i = 0; i < count; i++ )
					line.AddLinePoint( Vector3.Forward * i, Color.White, 2 );
				line.EndLine();
			}

			RenderSync.Overlapping = true;
			Record( 2 );
			RenderSync.HandOver();
			Record( 3 );
			Assert.AreEqual( 2, Draw( line ), "The old frame still generates two points." );

			// The line stops growing before the render thread draws the final segment.
			RenderSync.HandOver();
			Record( 3 );
			Assert.AreEqual( 3, Draw( line, prepare: false ), "The previous dispatch cannot satisfy the three-point draw." );

			Record( 3 );
			RenderSync.HandOver();
			Record( 4 );
			Assert.AreEqual( face == SceneLineObject.FaceMode.Camera ? 3 : 0, Draw( line ),
				"Only camera-facing lines regenerate unchanged points." );
		}
		finally
		{
			RenderSync.Overlapping = overlapping;
			world.Delete();
		}
	}

	[TestMethod]
	public void DrawOnlyIndicesGeneratedForTheCurrentLine()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var line = new SceneLineObject( world )
			{
				Face = SceneLineObject.FaceMode.Cylinder,
				TessellationLevel = 12,
				StartCap = SceneLineObject.CapStyle.Rounded,
				EndCap = SceneLineObject.CapStyle.Rounded
			};

			int Record( params Vector3[] points )
			{
				line.StartLine();
				foreach ( var point in points )
					line.AddLinePoint( point, Color.White, 2 );
				line.EndLine();
				RenderSync.HandOver();
				var draw = RecordDraw( line, true );
				return draw.Entries.ToArray().SingleOrDefault( e => e.Op == DrawRecording.Op.DrawIndexed ).I1;
			}

			Assert.AreEqual( 72, Record( Vector3.Zero, Vector3.Forward ) );
			Assert.AreEqual( 72, Record( Vector3.Zero, Vector3.Up ) );
			Assert.AreEqual( 0, Record( Vector3.Zero, Vector3.Zero ) );
			Assert.AreEqual( 72, Record( Vector3.Zero, Vector3.Up ) );
			line.Face = SceneLineObject.FaceMode.Normal;
			Assert.AreEqual( 120, Record( Vector3.Zero, Vector3.Up ) );
			Assert.AreEqual( 0, Record() );
		}
		finally
		{
			world.Delete();
		}
	}

	static int Draw( SceneLineObject line, bool prepare = true )
	{
		var into = RecordDraw( line, prepare );
		return into.Entries.ToArray().SingleOrDefault( e => e.Op == DrawRecording.Op.Dispatch ).Attributes?.GetInt( "PointCount" ) ?? 0;
	}

	static DrawRecording RecordDraw( SceneLineObject line, bool prepare )
	{
		var into = new DrawRecording();
		var backend = new RecordingRenderBackend();
		using var view = new RecordingFrameView { Into = into };
		backend.Begin( into, new RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
		RenderSync.MarkRenderThread( true );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, into, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
			if ( prepare && line.PreparesRunDraw ) line.PrepareRunDraw();
			line.RenderSceneObject();
		}
		finally
		{
			RenderSync.MarkRenderThread( false );
			backend.End();
		}

		return into;
	}
}
