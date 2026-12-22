#if PANEL_WIDGETS
using Editor;
using System;

namespace EditorTests.Widgets;

/// <summary>
/// The part of Qt's stylesheets that the editor uses.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetStyleTests : WidgetTest
{
	[TestMethod]
	public void SelectorsMatchTypesNamesAndProperties()
	{
		var window = Window();
		var child = new TestWidget( "child", window );
		window.SetStyles( """
			QWidget { background-color: #ff0000; }
			TestWidget#child { color: #00ff00; }
			TestWidget[big="true"] { min-width: 90px; }
			QPushButton { color: #0000ff; }
			""" );

		Assert.AreEqual( Color.Red, child.ComputedStyle.BackgroundColor );
		Assert.AreEqual( new Color( 0, 1, 0 ), child.ComputedStyle.Color );
		Assert.IsNull( window.ComputedStyle.Color );
		Assert.IsNull( child.ComputedStyle.MinWidth );

		child.SetProperty( "big", true );
		Assert.AreEqual( 90, child.ComputedStyle.MinWidth );
	}

	[TestMethod]
	public void ChildAndDescendantSelectors()
	{
		var window = Window();
		var child = new TestWidget( "child", window );
		var grandchild = new TestWidget( "grandchild", child );
		window.SetStyles( "#window > TestWidget { min-width: 5px; } #window TestWidget { min-height: 6px; }" );

		Assert.AreEqual( 5, child.ComputedStyle.MinWidth );
		Assert.IsNull( grandchild.ComputedStyle.MinWidth );
		Assert.AreEqual( 6, grandchild.ComputedStyle.MinHeight );
		Assert.IsNull( window.ComputedStyle.MinHeight );
	}

	[TestMethod]
	public void BordersHaveStyles()
	{
		var window = Window();
		var child = new TestWidget( "child", window );
		child.SetStyles( "TestWidget { border: 1px solid #ffffff; border-top: 2px dashed #ff0000; border-bottom: dotted 1px #00ff00; }" );

		var style = child.ComputedStyle;
		Assert.AreEqual( (PenStyle.Solid, 1f), (style.BorderStyle.Left, style.BorderWidth.Left) );
		Assert.AreEqual( (PenStyle.Dash, 2f, Color.Red), (style.BorderStyle.Top, style.BorderWidth.Top, style.BorderColor.Top) );
		Assert.AreEqual( (PenStyle.Dot, 1f), (style.BorderStyle.Bottom, style.BorderWidth.Bottom) );
	}

	[TestMethod]
	public void StatesFollowTheMouse()
	{
		var window = Window();
		var child = new TestWidget( "child", window ) { Size = 50 };
		child.SetStyles( "TestWidget { background-color: #000000; } TestWidget:hover { background-color: #ffffff; }" );
		window.Show();
		PostedEvents.Flush();

		Assert.AreEqual( Color.Black, child.ComputedStyle.BackgroundColor );
		Move( window, 10 );
		Assert.AreEqual( Color.White, child.ComputedStyle.BackgroundColor );
		Move( window, 90 );
		Assert.AreEqual( Color.Black, child.ComputedStyle.BackgroundColor );
	}

	[TestMethod]
	public void ChangingStateRedraws()
	{
		var window = Window();
		var child = new TestWidget( "child", window ) { Size = 50, Takes = true };
		child.SetStyles( "TestWidget:hover { color: #ffffff; } TestWidget:pressed { color: #ff0000; } TestWidget:read-only { color: #000000; }" );
		window.Show();
		PostedEvents.Flush();

		void Redraws( Action change, Color? color )
		{
			_ = child.ComputedStyle;
			child.Updates = 0;
			change();
			Assert.AreNotEqual( 0, child.Updates );
			Assert.AreEqual( color, child.ComputedStyle.Color );
		}

		Redraws( () => Move( window, 10 ), Color.White );
		Redraws( () => Press( window, 10 ), Color.Red );
		Redraws( () => Release( window, 10 ), Color.White );
		Redraws( () => Move( window, 90 ), null );
		Redraws( () => child.ReadOnly = true, Color.Black );
	}

	[TestMethod]
	public void AStateFromBeforeItWasStyledIsForgotten()
	{
		var window = Window();
		var child = new TestWidget( "child", window ) { Size = 50 };
		window.Show();
		PostedEvents.Flush();

		child.SetStyles( "TestWidget:hover { color: #ffffff; }" );
		Move( window, 10 );
		child.RefreshStyle();
		Assert.AreEqual( Color.White, child.ComputedStyle.Color );

		Move( window, 90 );
		Assert.IsNull( child.ComputedStyle.Color );
	}

	[TestMethod]
	public void TheClosestSheetWins()
	{
		Widget.SetApplicationStyles( "TestWidget#child { color: #ff0000; }" );
		var window = Window();
		var child = new TestWidget( "child", window );
		Assert.AreEqual( Color.Red, child.ComputedStyle.Color );

		window.SetStyles( "TestWidget { color: #ffffff; }" );
		Assert.AreEqual( Color.White, child.ComputedStyle.Color );
	}

	[TestMethod]
	public void BoxesAndColors()
	{
		var window = Window();
		window.SetStyles( "TestWidget { padding: 1px 2px 3px 4px; border: 2px solid rgba( 255, 0, 0, 128 ); border-radius: 3px; border-left: none; }" );
		var style = window.ComputedStyle;

		Assert.AreEqual( 1, style.Padding.Top );
		Assert.AreEqual( 2, style.Padding.Right );
		Assert.AreEqual( 3, style.Padding.Bottom );
		Assert.AreEqual( 4, style.Padding.Left );
		Assert.AreEqual( 2, style.BorderWidth.Top );
		Assert.AreEqual( 0, style.BorderWidth.Left );
		Assert.AreEqual( 128 / 255f, style.BorderColor.Top.a, 0.01f );
		Assert.AreEqual( 3, style.BorderRadius.Bottom );
	}

	[TestMethod]
	public void SizesInASheetLimitTheWidget()
	{
		var window = Window();
		window.Layout = Layout.Column();
		var child = window.Layout.Add( new TestWidget( "child" ) );
		child.SetStyles( "TestWidget { min-height: 30px; max-height: 30px; }" );
		window.Show();
		PostedEvents.Flush();

		Assert.AreEqual( 30, child.Height );
	}
}
#endif
