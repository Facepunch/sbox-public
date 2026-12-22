#if PANEL_WIDGETS
using Editor;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests.Widgets;

/// <summary>
/// Buttons, checkboxes, labels and the status bar.
/// </summary>
[TestClass, DoNotParallelize]
public class ButtonTests : ControlTest
{
	readonly List<string> _log = new();

	string Taken()
	{
		var log = string.Join( ' ', _log );
		_log.Clear();
		return log;
	}

	Button MakeButton() => Show( new Button( "Text" )
	{
		Pressed = () => _log.Add( "pressed" ),
		Released = () => _log.Add( "released" ),
		Clicked = () => _log.Add( "clicked" ),
		Toggled = () => _log.Add( "toggled" )
	} );

	[TestMethod]
	public void ClickingAButton()
	{
		var button = MakeButton();
		var window = button.GetWindow();
		Press( window, 10 );
		Assert.AreEqual( "pressed", Taken() );
		Release( window, 10 );
		Assert.AreEqual( "released clicked", Taken() );

		Press( window, 10 );
		Move( window, new Vector2( 10, 100 ) );
		Assert.AreEqual( "pressed released", Taken() );
		Release( window, new Vector2( 10, 100 ) );
		Assert.AreEqual( "", Taken(), "Let go of outside it." );

		Press( window, 10, MouseButtons.Right );
		Release( window, 10, MouseButtons.Right );
		Assert.AreEqual( "", Taken() );

		button.Focus();
		Key( button, KeyCode.Space );
		Assert.AreEqual( "pressed released clicked", Taken() );

		button.Enabled = false;
		Click( button, 10 );
		Assert.AreEqual( "", Taken() );
	}

	[TestMethod]
	public void TogglesToggle()
	{
		var button = MakeButton();
		button.IsChecked = true;
		Assert.IsFalse( button.IsChecked, "It isn't a toggle." );

		button.IsToggle = true;
		Click( button, 10 );
		Assert.IsTrue( button.IsChecked );
		Assert.AreEqual( "pressed toggled released clicked", Taken() );
		button.IsChecked = false;
		Assert.AreEqual( "toggled", Taken() );
	}

	[TestMethod]
	public void ButtonSizes()
	{
		var button = MakeButton();
		Assert.AreEqual( new LayoutSize( 75, 24 ), button.QuerySizeHint() );
		button.Text = "Something rather longer than that";
		Assert.AreEqual( TextFont.Default.WidthOf( button.Text ) + 10, button.QuerySizeHint().Width );
		button.Icon = "add";
		Assert.AreEqual( new LayoutSize( TextFont.Default.WidthOf( button.Text ) + 30, 26 ), button.QuerySizeHint() );
		button.SetStyles( "padding: 2px 5px;" );
		Assert.AreEqual( new LayoutSize( TextFont.Default.WidthOf( button.Text ) + 30, 20 ), button.QuerySizeHint() );
	}

	[TestMethod]
	public void CheckboxStates()
	{
		var box = Show( new Checkbox( "Text" )
		{
			Toggled = () => _log.Add( "toggled" ),
			StateChanged = x => _log.Add( $"{x}" ),
			Clicked = () => _log.Add( "clicked" )
		} );

		Click( box, 10 );
		Assert.IsTrue( box.Value );
		Assert.AreEqual( "toggled On clicked", Taken() );
		Click( box, new Vector2( 190, 10 ) );
		Assert.IsTrue( box.Value, "That's past the text." );

		box.TriState = true;
		Click( box, 10 );
		Assert.AreEqual( CheckState.Off, box.State );
		Click( box, 10 );
		Assert.AreEqual( CheckState.Partial, box.State );
		Taken();
		box.Value = true;
		Assert.AreEqual( CheckState.Partial, box.State );
		box.State = CheckState.On;
		Assert.AreEqual( "On", Taken() );
		Assert.AreEqual( 19, box.QuerySizeHint().Height );
	}

	[TestMethod]
	public void LabelSizes()
	{
		var label = Show( new Label( "Some text" ) );
		var font = TextFont.Default;
		Assert.AreEqual( new LayoutSize( font.WidthOf( "Some text" ), 14 ), label.QuerySizeHint() );

		label.Text = "one\ntwo";
		Assert.AreEqual( 28, label.QuerySizeHint().Height );
		label.Margin = 5;
		Assert.AreEqual( 38, label.QuerySizeHint().Height );
		label.Margin = 0;
		label.ContentMargins = new Sandbox.UI.Margin( 8, 1, 4, 2 );
		Assert.AreEqual( new LayoutSize( font.WidthOf( "one" ) + 12, 31 ), label.QuerySizeHint() );
		label.ContentMargins = 0;
		label.Indent = 10;
		Assert.AreEqual( font.WidthOf( "one" ) + 10, label.QuerySizeHint().Width );
		label.Indent = 0;

		label.Text = string.Join( ' ', Enumerable.Repeat( "word", 60 ) );
		var width = label.QuerySizeHint().Width;
		Assert.IsFalse( label.HasHeightForWidth );
		label.WordWrap = true;
		Assert.IsTrue( label.HasHeightForWidth );
		Assert.IsTrue( label.QuerySizeHint().Width < width / 2 );
		Assert.IsTrue( label.QueryMinimumSizeHint().Width < 40 );
		Assert.IsTrue( label.HeightForWidth( 100 ) > label.HeightForWidth( 300 ) );
		Assert.AreEqual( 14, label.HeightForWidth( 5000 ) );
	}

	[TestMethod]
	public void LabelStyles()
	{
		Widget.SetApplicationStyles( "Label[type=\"title\"] { font-size: 26px; margin-bottom: 10px; } QLabel { color: #ff0000; }" );
		var title = Show( new Label.Title( "Text" ) );
		Assert.AreEqual( new TextFont( null, 26, 400 ).LineHeight + 10, title.QuerySizeHint().Height );
		Assert.AreEqual( Color.Red, title.ComputedStyle.Color );
		title.Color = Color.Blue;
		Assert.AreEqual( Color.Blue, title.ComputedStyle.Color );
	}

	[TestMethod]
	public void LabelLinksAndSelection()
	{
		var label = Show( new Label( "<a href=\"thing://x\">link</a> and text" ) { OpenExternalLinks = false } );
		var window = label.GetWindow();
		Move( window, new Vector2( 5, 12 ) );
		Assert.AreEqual( CursorShape.Finger, label.GetEffectiveCursor( out _ ) );
		Move( window, new Vector2( 40, 12 ) );
		Assert.AreEqual( CursorShape.Arrow, label.GetEffectiveCursor( out _ ) );

		// Pressing plain text is for what the label's on
		var parent = (TestWidget)label.Parent;
		parent.Taken();
		Click( label, new Vector2( 40, 12 ) );
		StringAssert.Contains( parent.Taken(), "press" );

		label.TextSelectable = true;
		Click( label, new Vector2( 5, 12 ), doubleClick: true );
		Assert.IsTrue( label.IsFocused );
		Key( label, KeyCode.C, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "link", Clipboard );
	}

	[TestMethod]
	public void StatusBarMessages()
	{
		var bar = Show( new StatusBar( null ), 300, 30 );
		var left = new Label( "left" );
		var right = new Label( "right" );
		bar.AddWidgetLeft( left );
		bar.AddWidgetRight( right );
		PostedEvents.Flush();
		Assert.IsTrue( left.Visible && right.Visible );
		Assert.IsTrue( left.Position.x < 10 && right.Position.x > 200, $"{left.Position} {right.Position}" );

		bar.ShowMessage( "hello", 0 );
		Assert.IsFalse( left.Visible );
		Assert.IsTrue( right.Visible );
		bar.ShowMessage( "", 0 );
		Assert.IsTrue( left.Visible );
	}
}
#endif
