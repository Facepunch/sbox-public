using Editor;
using System;
using Slot = Editor.Paint.FadeSlot;

namespace EditorTests.Widgets;

/// <summary>
/// What fades, glides and scrolls, a moment at a time.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetAnimationTests : WidgetTest
{
	double _now;

	[TestInitialize]
	public void StopTheClock()
	{
		RealTime.SimulatedNow = _now = 100;
		EditorPreferences.Animations = true;
		WidgetHost.CreateWindow = _ => new LimitedWindow();
	}

	[TestCleanup]
	public void StartTheClock()
	{
		RealTime.SimulatedNow = null;
		EditorPreferences.Animations = true;
	}

	void Pass( double seconds ) => RealTime.SimulatedNow = _now += seconds;

	TestWidget Shown()
	{
		var window = Window( new Window { StatusBar = null } );
		var widget = new TestWidget( "widget", window );
		window.Show();
		return widget;
	}

	static float Fade( Widget widget, bool on ) => ((IFades)widget).Fade( Slot.Hover, on, 0.1f );

	[TestMethod]
	public void FadesOverAMoment()
	{
		var widget = Shown();
		Assert.AreEqual( 0, Fade( widget, false ) );
		Assert.AreEqual( 0, Fade( widget, true ), 0.001f );

		Pass( 0.05 );
		var half = Fade( widget, true );
		Assert.IsTrue( half is > 0.4f and < 0.95f, $"{half}" );

		// Turned round half way, it goes back from there
		Assert.AreEqual( half, Fade( widget, false ), 0.001f );
		Pass( 0.2 );
		Assert.AreEqual( 0, Fade( widget, false ) );
	}

	[TestMethod]
	public void StartsAsItIs() => Assert.AreEqual( 1, Fade( Shown(), true ) );

	[TestMethod]
	public void NothingFadesWithAnimationsOff()
	{
		var widget = Shown();
		Fade( widget, false );
		EditorPreferences.Animations = false;
		Assert.AreEqual( 1, Fade( widget, true ) );
	}

	[TestMethod]
	public void GlidesFromOnePlaceToTheNext()
	{
		var widget = Shown();
		var from = new Rect( 0, 0, 10, 10 );
		var to = new Rect( 100, 0, 30, 10 );
		Assert.AreEqual( from, widget.Glide( from ), "there's nowhere to come from" );
		Assert.AreEqual( from, widget.Glide( to ) );

		Pass( 0.05 );
		Assert.IsTrue( widget.Glide( to ).Left is > 0 and < 100 );
		Pass( 1 );
		Assert.AreEqual( to, widget.Glide( to ) );

		Assert.AreEqual( default, widget.Glide( default ) );
		Assert.AreEqual( from, widget.Glide( from ) );
	}

	[TestMethod]
	public void TextCanBeReadOnAnyButton()
	{
		Assert.AreEqual( Theme.TextDark, Theme.TextOn( Color.White ) );
		Assert.AreEqual( Theme.TextSelected, Theme.TextOn( Theme.Active ) );
		Assert.AreEqual( Theme.Text, Theme.TextOn( Theme.ButtonBackground ) );
		Assert.AreEqual( Theme.Text, Theme.TextOn( Theme.Primary.WithAlpha( 0.1f ) ), "what's behind shows through" );
		Assert.AreEqual( Theme.TextDisabled, Theme.TextOn( Theme.Primary, false ) );
	}

	[TestMethod]
	public void OnlyTheKeyboardShowsWhichButtonHasFocus()
	{
		var window = Window( new Window { StatusBar = null } );
		var button = new Button( "button", window );
		window.Show();
		WidgetInput.SetActiveWindow( window );

		button.Focus();
		Assert.IsFalse( button.ShowsFocus );
		button.Blur();
		button.SetFocus( FocusChangeReason.Tab );
		Assert.IsTrue( button.ShowsFocus );
	}
}
