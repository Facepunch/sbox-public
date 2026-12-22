#if PANEL_WIDGETS
using Editor;
using System;

namespace EditorTests.Widgets;

/// <summary>
/// Destroying is put off until no widget's code is running, but shows straight away.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetLifetimeTests : WidgetTest
{
	[TestMethod]
	public void DestroyingIsPutOff()
	{
		var window = Window();
		var child = new TestWidget( "child", window );
		window.Show();
		child.Taken();

		child.Destroy();
		Assert.IsFalse( child.IsValid );
		Assert.IsFalse( window.Children.Any() );
		Assert.AreEqual( "hidden", child.Taken() );

		PostedEvents.Flush();
		Assert.AreEqual( "destroyed", child.Taken() );

		child.Destroy();
		PostedEvents.Flush();
		Assert.AreEqual( "", child.Taken() );
	}

	[TestMethod]
	public void ChildrenGoWithTheirParent()
	{
		var parent = new TestWidget( "parent" );
		var child = new TestWidget( "child", parent );
		var layout = parent.Layout = Layout.Column();
		var cell = layout.Add( new TestWidget( "cell" ) );

		parent.Destroy();
		PostedEvents.Flush();

		Assert.AreEqual( "destroyed", child.Taken() );
		Assert.AreEqual( "destroyed", cell.Taken() );
		Assert.IsFalse( child.IsValid );
		Assert.IsFalse( layout.IsValid );
	}

	sealed class ClosesItself( Widget parent ) : TestWidget( "closes", parent )
	{
		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;
			GetWindow().Destroy();

			// Something in here ran the event loop, as a blocking menu does. It mustn't destroy this under us.
			PostedEvents.Flush();
			Log.Add( "after" );
		}
	}

	[TestMethod]
	public void NothingIsDestroyedWhileItsCodeRuns()
	{
		var window = Window();
		var widget = new ClosesItself( window ) { Size = 50 };
		window.Show();
		PostedEvents.Flush();
		widget.Taken();

		Press( window, 10 );
		var log = widget.Taken();
		Assert.IsTrue( log.IndexOf( "after", StringComparison.Ordinal ) < log.IndexOf( "destroyed", StringComparison.Ordinal ), log );
	}

	[TestMethod]
	public void ReplacingAWidgetInALayoutForgetsTheOldOne()
	{
		var window = Window();
		window.Layout = Layout.Column();
		var old = window.Layout.Add( new TestWidget( "old" ) { Hint = 10 } );
		window.Show();
		PostedEvents.Flush();

		window.Layout.Clear( true );
		var replacement = window.Layout.Add( new TestWidget( "new" ) { Hint = 10 } );
		PostedEvents.Flush();

		Assert.IsFalse( old.IsValid );
		Assert.AreEqual( window.Size, replacement.Size );
	}

	[TestMethod]
	public void ClosingHidesOrDestroys()
	{
		var window = Window();
		window.Show();
		window.Close();
		Assert.IsTrue( window.IsValid );
		Assert.IsFalse( window.Visible );

		window.Show();
		window.DeleteOnClose = true;
		window.Close();
		Assert.IsFalse( window.IsValid );
	}

	[TestMethod]
	public void AnIdleFrameAllocatesNothing()
	{
		var window = Window();
		window.Layout = Layout.Column();
		for ( var i = 0; i < 20; i++ ) window.Layout.Add( new TestWidget( $"{i}" ) { Hint = 10 } );
		window.Show();
		Move( window, 10 );
		for ( var i = 0; i < 10; i++ ) WidgetInput.Frame();

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( var i = 0; i < 100; i++ ) WidgetInput.Frame();
		Assert.AreEqual( 0, GC.GetAllocatedBytesForCurrentThread() - before );
	}
}
#endif
