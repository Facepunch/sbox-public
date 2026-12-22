#if PANEL_WIDGETS
using Editor;
using Sandbox.UI;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class WidgetPaintTests : WidgetTest
{
	/// <summary>
	/// Whether a widget is drawn again after something's done.
	/// </summary>
	static bool Redraws( Widget widget, System.Action what )
	{
		Assert.IsTrue( widget.DrawnBy.TryGetDrawKey( out var drawn ) );
		what();
		return !widget.DrawnBy.DrawKeyHolds( drawn );
	}

	[TestMethod]
	public void UpdateRedrawsWhatsInside()
	{
		var window = Window();
		var middle = new TestWidget( "middle", window );
		var inside = new TestWidget( "inside", middle );
		var beside = new TestWidget( "beside", window );
		window.Show();
		window.AttachPanel( new Panel() );
		inside.Updates = 0;

		Assert.IsTrue( Redraws( inside, middle.Update ), "tools update a widget to redraw its children" );
		Assert.IsTrue( Redraws( inside, window.Update ) );
		Assert.IsFalse( Redraws( window, middle.Update ) );
		Assert.IsFalse( Redraws( beside, middle.Update ) );
		Assert.AreEqual( 0, inside.Updates, "nobody called its Update" );

		inside.UpdatesEnabled = false;
		Assert.IsFalse( Redraws( inside, window.Update ) );
		Assert.IsTrue( Redraws( inside, () => inside.UpdatesEnabled = true ) );
	}
}
#endif
