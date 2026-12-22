#if PANEL_WIDGETS
using Editor;

namespace EditorTests.Widgets;

/// <summary>
/// Who has the keyboard, and who gets the keys.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetFocusTests : WidgetTest
{
	TestWidget _window;
	TestWidget _a;
	TestWidget _b;

	[TestInitialize]
	public void MakeWidgets()
	{
		_window = Window();
		_a = new TestWidget( "a", _window ) { Size = 20, FocusMode = FocusMode.TabOrClick };
		_b = new TestWidget( "b", _window ) { Position = 40, Size = 20, FocusMode = FocusMode.TabOrClick };
		_window.Show();
		PostedEvents.Flush();
		_a.Focus();
		_a.Log.Clear();
		_b.Log.Clear();
		_window.Log.Clear();
	}

	[TestMethod]
	public void ClickingFocuses()
	{
		Press( _window, 45 );
		Assert.IsTrue( _b.IsFocused );
		Assert.AreEqual( "blur:Mouse", _a.Taken() );
		StringAssert.Contains( _b.Taken(), "focus:Mouse" );

		// Somewhere that doesn't take the keyboard leaves it where it is
		Release( _window, 45 );
		Press( _window, 90 );
		Assert.IsTrue( _b.IsFocused );
	}

	[TestMethod]
	public void TabGoesRoundInTheOrderTheyWereMade()
	{
		var none = new TestWidget( "none", _window ) { FocusMode = FocusMode.Click };
		var c = new TestWidget( "c", _window ) { FocusMode = FocusMode.Tab };
		none.Show();
		c.Show();

		Key( _window, KeyCode.Tab );
		Assert.IsTrue( _b.IsFocused );
		Key( _window, KeyCode.Tab );
		Assert.IsTrue( c.IsFocused );
		Key( _window, KeyCode.Tab );
		Assert.IsTrue( _a.IsFocused );
		Key( _window, KeyCode.Backtab );
		Assert.IsTrue( c.IsFocused );

		_b.Hide();
		Key( _window, KeyCode.Backtab );
		Assert.IsTrue( _a.IsFocused );
	}

	[TestMethod]
	public void AProxyTakesTheFocus()
	{
		var outer = new TestWidget( "outer", _window ) { FocusProxy = _b };
		outer.Show();
		outer.Focus();

		Assert.AreEqual( _b, WidgetInput.FocusWidget );
		Assert.IsTrue( outer.IsFocused );
	}

	[TestMethod]
	public void FocusGoesToWhoeverHadItWhenTheWindowComesBack()
	{
		var other = Window();
		other.Show();
		Assert.IsNull( WidgetInput.FocusWidget );
		Assert.AreEqual( "blur:ActiveWindow", _a.Taken() );

		_b.Focus( activateWindow: false );
		Assert.IsFalse( _b.IsFocused );

		WidgetInput.SetActiveWindow( _window );
		Assert.IsTrue( _b.IsFocused );
		Assert.AreEqual( "focus:ActiveWindow", _b.Taken() );
	}

	[TestMethod]
	public void KeysGoUpFromTheFocusWidget()
	{
		var child = new TestWidget( "child", _a ) { FocusMode = FocusMode.Click };
		child.Show();
		child.Focus();
		child.Taken();
		_a.Takes = true;
		_a.Log.Clear();

		Key( _window, KeyCode.X, "x" );
		Assert.AreEqual( "key:X:x", child.Taken() );
		Assert.AreEqual( "key:X:x", _a.Taken() );
		Assert.AreEqual( "", _window.Taken() );
	}

	[TestMethod]
	public void AKeyWaitsForWhatItTypes()
	{
		WidgetInput.Key( _window, new KeyPress { Key = KeyCode.X }, true );
		Assert.AreEqual( "", _a.Taken() );
		WidgetInput.Text( _window, "x" );
		Assert.AreEqual( "key:X:x", _a.Taken() );

		// Nothing came of it: it still counts as a key by the next frame
		WidgetInput.Key( _window, new KeyPress { Key = KeyCode.X }, true );
		WidgetInput.Frame();
		Assert.AreEqual( "key:X:", _a.Taken() );
	}

	[TestMethod]
	public void HidingTheFocusWidgetMovesTheFocus()
	{
		_a.Hide();
		Assert.IsTrue( _b.IsFocused );
		_b.Hide();
		Assert.IsNull( WidgetInput.FocusWidget );
	}

	[TestMethod]
	public void FocusWaitsForAHiddenWidget()
	{
		var late = new TestWidget( "late", _window ) { FocusMode = FocusMode.Click };
		Assert.IsFalse( late.Visible );
		late.Focus();
		Assert.IsFalse( late.IsFocused );
		late.Show();
		Assert.IsTrue( late.IsFocused );
	}

	/// <summary>
	/// The editor registers every shortcut there is when it starts. Here it's only the ones on a type.
	/// </summary>
	static void RegisterShortcuts<T>()
	{
		var types = new Sandbox.Internal.TypeLibrary();
		types.AddAssembly( typeof( T ).Assembly, true );

		EditorShortcuts.Entries.Clear();
		foreach ( var method in types.GetMethodsWithAttribute<ShortcutAttribute>( false ) )
		{
			if ( method.Method.TypeDescription.TargetType == typeof( T ) )
				EditorShortcuts.Entries.Add( new EditorShortcuts.Entry( method.Method, method.Attribute ) );
		}
	}

	[TestCleanup]
	public void ForgetShortcuts() => EditorShortcuts.Entries.Clear();

	sealed class ShortcutWidget( string name, Widget parent ) : TestWidget( name, parent )
	{
		[Shortcut( "test.widget-shortcut", "Q", ShortcutType.Widget )]
		public void OnQ() => Log.Add( "shortcut" );

		[Shortcut( "test.window-shortcut", "CTRL+W", ShortcutType.Window )]
		public void OnW() => Log.Add( "window-shortcut" );
	}

	[TestMethod]
	public void ShortcutsComeFromTheWindowsKeys()
	{
		RegisterShortcuts<ShortcutWidget>();
		var widget = new ShortcutWidget( "shortcuts", _window ) { FocusMode = FocusMode.Click };
		widget.Show();
		widget.Focus();
		widget.Taken();

		Key( _window, KeyCode.Q, "q" );
		Assert.AreEqual( "shortcut", widget.Taken() );

		// Only what's focused has widget shortcuts; the window's work from anywhere in it
		_a.Focus();
		widget.Taken();
		Key( _window, KeyCode.Q, "q" );
		Assert.AreEqual( "", widget.Taken() );
		StringAssert.Contains( _a.Taken(), "key:Q:q" );

		Key( _window, KeyCode.W, modifiers: KeyboardModifiers.Ctrl );
		Assert.AreEqual( "window-shortcut", widget.Taken() );
	}

	[TestMethod]
	public void TypingIsntAShortcut()
	{
		RegisterShortcuts<ShortcutWidget>();
		var widget = new ShortcutWidget( "text", _window ) { FocusMode = FocusMode.Click, Types = true };
		widget.Show();
		widget.Focus();
		widget.Taken();

		Key( _window, KeyCode.Q, "q" );
		Assert.AreEqual( "key:Q:q", widget.Taken() );
	}
}
#endif
