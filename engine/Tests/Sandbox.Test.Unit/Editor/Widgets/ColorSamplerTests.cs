#if PANEL_WIDGETS
using Editor;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class ColorSamplerTests : WidgetTest
{
	[TestMethod]
	public void MovingToAnotherScreenKeepsPicking()
	{
		var finished = 0;
		var left = Overlay( 0 );
		var right = Overlay( 100 );

		// The system tells the window that lost the keyboard first
		WidgetInput.SetActiveWindow( left );
		WidgetInput.SetActiveWindow( null );
		WidgetInput.SetActiveWindow( right );
		left.CancelIfBlurred();
		right.CancelIfBlurred();
		Assert.AreEqual( 0, finished );

		WidgetInput.SetActiveWindow( null );
		right.CancelIfBlurred();
		right.CancelIfBlurred();
		Assert.AreEqual( 1, finished );

		ColorSamplerOverlay Overlay( float x )
		{
			var screen = new ScreenInfo( new Rect( x, 0, 100, 100 ), new Rect( x, 0, 100, 100 ), 1 );
			return new ColorSamplerOverlay( screen, new Pixmap( 100, 100 ) ) { OnFinished = _ => finished++ };
		}
	}
}
#endif
