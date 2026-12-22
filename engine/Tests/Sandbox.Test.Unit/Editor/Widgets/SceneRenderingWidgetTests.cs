#if PANEL_WIDGETS
using Editor;

namespace EditorTests.Widgets;

/// <summary>
/// The parts of a 3D view that aren't its rendering.
/// </summary>
[TestClass, DoNotParallelize]
public class SceneRenderingWidgetTests : WidgetTest
{
	[TestMethod]
	public void TheMouseGoesThroughAnOverlayButNotWhatsInIt()
	{
		var window = Window();
		var view = new SceneRenderingWidget( window ) { Size = new Vector2( 200, 100 ) };
		var overlay = new TestWidget( "overlay", window ) { Size = new Vector2( 200, 100 ) };
		var tool = new TestWidget( "tool", overlay ) { Position = 10, Size = new Vector2( 30, 30 ) };
		view.AddOverlay( overlay );
		window.Show();
		PostedEvents.Flush();
		overlay.Log.Clear();

		Move( window, new Vector2( 100, 50 ) );
		Assert.IsTrue( view.IsUnderMouse );
		Assert.AreEqual( "", overlay.Taken() );

		Press( window, new Vector2( 100, 50 ) );
		Release( window, new Vector2( 100, 50 ) );
		Assert.IsTrue( view.IsFocused );

		// A press the tool leaves doesn't get to the view behind it
		Move( window, 20 );
		Assert.IsFalse( view.IsUnderMouse );
		Assert.IsTrue( tool.IsUnderMouse );
	}

	[TestMethod]
	public void WithNoSceneThereIsNoRay()
	{
		var view = new SceneRenderingWidget( Window() );
		Assert.AreEqual( default, view.GetRay( 10 ) );
		view.UpdateGizmoInputs();
		Assert.IsNull( view.CreateSceneEditorCamera() );
	}

	[TestMethod]
	public void ItIsGoneOnceDestroyed()
	{
		var window = Window();
		var view = new SceneRenderingWidget( window );
		Assert.IsNotNull( view.GizmoInstance );

		view.Destroy();
		PostedEvents.Flush();
		Assert.IsFalse( view.IsValid );
		Assert.IsNull( view.GizmoInstance );

		SceneRenderingWidget.ShutdownRendering();
	}
}
#endif
