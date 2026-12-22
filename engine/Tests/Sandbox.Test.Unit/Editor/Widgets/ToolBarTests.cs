#if PANEL_WIDGETS
using Editor;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class ToolBarTests : WidgetTest
{
	ToolBar Create( int width = 300 )
	{
		var bar = Window( new ToolBar( null, "Tools" ) );
		bar.Size = new Vector2( width, 40 );
		bar.Visible = true;
		return bar;
	}

	static Widget Part( ToolBar bar, int index ) => bar.Children.ElementAt( index );

	static void Click( ToolBar bar, Widget part )
	{
		var at = part.Position + part.Size * 0.5f;
		Press( bar, at );
		Release( bar, at );
		PostedEvents.Flush();
	}

	[TestMethod]
	public void ClickTriggers()
	{
		var bar = Create();
		Assert.AreEqual( "Tools", bar.Title );
		Assert.AreEqual( "Tools", bar.Name );

		var clicks = 0;
		var option = bar.AddOption( "Save", "save", () => clicks++ );
		option.Checkable = true;
		PostedEvents.Flush();

		var button = Part( bar, 0 );
		Click( bar, button );
		Assert.AreEqual( 1, clicks );
		Assert.IsTrue( option.Checked );
		Assert.AreEqual( "Save", button.ToolTip );

		option.Enabled = false;
		Click( bar, button );
		Assert.AreEqual( 1, clicks );

		// Let go of somewhere else
		option.Enabled = true;
		Press( bar, button.Position + 2 );
		Release( bar, new Vector2( 290, 2 ) );
		Assert.AreEqual( 1, clicks );
	}

	[TestMethod]
	public void SizesFollowStyle()
	{
		var bar = Create();
		bar.AddOption( "Save", "save" );
		PostedEvents.Flush();

		var button = Part( bar, 0 );
		var width = button.Width;

		bar.SetIconSize( 40 );
		PostedEvents.Flush();
		Assert.AreEqual( width + 16, button.Width );

		bar.ButtonStyle = ToolButtonStyle.TextBesideIcon;
		PostedEvents.Flush();
		Assert.IsTrue( button.Width > width + 16 );
	}

	[TestMethod]
	public void WidgetsAndSeparators()
	{
		var bar = Create();
		bar.AddOption( "Save", "save" );
		bar.AddSeparator();
		var widget = bar.AddWidget( new TestWidget( "wide" ) { Hint = new Vector2( 50, 20 ), HorizontalSizeMode = SizeMode.CanGrow | SizeMode.Expand } );
		PostedEvents.Flush();

		Assert.IsTrue( Part( bar, 0 ).Position.x < Part( bar, 1 ).Position.x );
		Assert.IsTrue( Part( bar, 1 ).Position.x < widget.Position.x );
		Assert.IsTrue( widget.Position.x + widget.Width > 290, "It gets the rest" );
	}

	[TestMethod]
	public void ClearDestroysOnlyItsOwnOptions()
	{
		var bar = Create();
		var own = bar.AddOption( "Save" );
		var widget = bar.AddWidget( new TestWidget() );
		PostedEvents.Flush();

		bar.Clear();
		PostedEvents.Flush();
		Assert.IsFalse( own.IsValid || widget.IsValid );
		Assert.AreEqual( 0, bar.Children.Count() );
	}

	[TestMethod]
	public void DestroyedOptionLeaves()
	{
		var bar = Create();
		var option = bar.AddOption( "Save" );
		option.Destroy();
		PostedEvents.Flush();
		Assert.AreEqual( 0, bar.Children.Count() );
	}
}
#endif
