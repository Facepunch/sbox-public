#if PANEL_WIDGETS
using Editor;
using System.Collections.Generic;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class LineEditTests : ControlTest
{
	sealed class Edit : LineEdit
	{
		public List<string> Log = new();
		public bool TakesKeys;

		public string Taken()
		{
			var log = string.Join( ' ', Log );
			Log.Clear();
			return log;
		}

		protected override void OnTextChanged( string value ) { Log.Add( $"changed:{value}" ); base.OnTextChanged( value ); }
		protected override void OnTextEdited( string value ) { Log.Add( $"edited:{value}" ); base.OnTextEdited( value ); }
		protected override void OnReturnPressed() { Log.Add( "return" ); base.OnReturnPressed(); }
		protected override void OnEditingFinished() { Log.Add( "finished" ); base.OnEditingFinished(); }

		protected override void OnKeyPress( KeyEvent e )
		{
			if ( TakesKeys ) e.Accepted = true;
			base.OnKeyPress( e );
		}
	}

	Edit Focused()
	{
		var edit = Show( new Edit() );
		edit.Focus();
		edit.Taken();
		return edit;
	}

	[TestMethod]
	public void TypingRaisesEditedThenChanged()
	{
		var edit = Focused();
		var started = 0;
		edit.EditingStarted += () => started++;

		Type( edit, "hi" );
		Assert.AreEqual( "hi", edit.Text );
		Assert.AreEqual( "edited:h changed:h edited:hi changed:hi", edit.Taken() );
		Assert.AreEqual( 1, started );

		edit.Text = "set";
		Assert.AreEqual( "changed:set", edit.Taken() );
		Assert.AreEqual( 3, edit.CursorPosition );
		edit.Text = "set";
		Assert.AreEqual( "", edit.Taken() );

		edit.Undo();
		Assert.AreEqual( "set", edit.Text, "Setting it can't be undone." );
	}

	[TestMethod]
	public void ReturnFinishesAndGoesOnToTheParent()
	{
		var edit = Focused();
		var parent = (TestWidget)edit.Parent;
		parent.Taken();

		Key( edit, KeyCode.Return );
		Assert.AreEqual( "return finished", edit.Taken() );
		StringAssert.Contains( parent.Taken(), "key:Return" );
		Assert.IsTrue( edit.IsFocused );

		edit.Focus();
		Key( edit, KeyCode.Escape );
		Assert.AreEqual( "finished", edit.Taken() );
		Assert.IsFalse( edit.IsFocused );
	}

	[TestMethod]
	public void ASubclassCanKeepKeysToItself()
	{
		var edit = Focused();
		edit.TakesKeys = true;
		Type( edit, "a" );
		Assert.AreEqual( "", edit.Text );
	}

	[TestMethod]
	public void LettersArentShortcutsWhileTyping()
	{
		var edit = Focused();
		Assert.IsTrue( edit.IsTextInput );
		edit.ReadOnly = true;
		Assert.IsFalse( edit.IsTextInput );
		Type( edit, "a" );
		Assert.AreEqual( "", edit.Text );
		edit.Text = "set";
		Assert.AreEqual( "set", edit.Text );
	}

	[TestMethod]
	public void ValueIsntSetWhileFocused()
	{
		var edit = Focused();
		edit.Text = "a";
		edit.Value = "b";
		Assert.AreEqual( "a", edit.Text );
		edit.Blur();
		edit.Value = "b";
		Assert.AreEqual( "b", edit.Text );
	}

	[TestMethod]
	public void SelectionIsMinusOneWithoutOne()
	{
		var edit = Focused();
		edit.Text = "hello";
		Assert.AreEqual( (-1, -1, false, ""), (edit.SelectionStart, edit.SelectionEnd, edit.HasSelectedText, edit.SelectedText) );
		edit.SetSelection( 1, 3 );
		Assert.AreEqual( (1, 4, true, "ell"), (edit.SelectionStart, edit.SelectionEnd, edit.HasSelectedText, edit.SelectedText) );
		Assert.AreEqual( 4, edit.CursorPosition );
		edit.Insert( "X" );
		Assert.AreEqual( "hXo", edit.Text );
		edit.Undo();
		Assert.AreEqual( "hello", edit.Text );
		edit.Deselect();
		Assert.IsFalse( edit.HasSelectedText );
		edit.Clear();
		Assert.AreEqual( "", edit.Text );
	}

	[TestMethod]
	public void LongestTextAndValidator()
	{
		var edit = Focused();
		edit.MaxLength = 4;
		Clipboard = "ab\ncdef";
		edit.Paste();
		Assert.AreEqual( "ab c", edit.Text );
		Type( edit, "x" );
		Assert.AreEqual( "ab c", edit.Text );

		edit.Text = "";
		edit.MaxLength = 100;
		edit.RegexValidator = @"^[a-z0-9 \._-]{1,8}$";
		edit.Taken();
		Type( edit, "a!b" );
		Assert.AreEqual( "ab", edit.Text );
		Key( edit, KeyCode.Backspace );
		Key( edit, KeyCode.Backspace );
		Assert.AreEqual( "", edit.Text );
		edit.Taken();
		Key( edit, KeyCode.Return );
		Assert.AreEqual( "", edit.Taken(), "Empty isn't acceptable here." );
	}

	[TestMethod]
	public void NewLinesSurviveBeingSet()
	{
		var edit = Focused();
		edit.Text = "a\nb";
		Assert.AreEqual( "a\nb", edit.Text );
		edit.CursorPosition = 0;
		Type( edit, "x" );
		Assert.AreEqual( "xa\nb", edit.Text );
	}

	[TestMethod]
	public void TabSelectsAllAndClickingPlacesTheCaret()
	{
		var edit = Show( new Edit() );
		edit.Text = "hello there";
		var other = new Edit { Parent = edit.Parent, Position = new Vector2( 0, 50 ), Visible = true };
		other.Focus();

		Key( other, KeyCode.Tab );
		Assert.IsTrue( edit.IsFocused );
		Assert.AreEqual( "hello there", edit.SelectedText );

		Click( edit, new Vector2( 3, 12 ) );
		Assert.AreEqual( 0, edit.CursorPosition );
		Assert.IsFalse( edit.HasSelectedText );
		Click( edit, new Vector2( 190, 12 ) );
		Assert.AreEqual( 11, edit.CursorPosition );

		Click( edit, new Vector2( 10, 12 ), doubleClick: true );
		Assert.AreEqual( "hello", edit.SelectedText );

		other.Focus();
		Assert.IsFalse( edit.HasSelectedText );
	}

	[TestMethod]
	public void DraggingSelects()
	{
		var edit = Focused();
		edit.Text = "hello there";
		var window = edit.GetWindow();
		Press( window, new Vector2( 3, 12 ) );
		Move( window, new Vector2( 500, 12 ) );
		Assert.AreEqual( "hello there", edit.SelectedText );
		Release( window, new Vector2( 500, 12 ) );
		Move( window, new Vector2( 3, 12 ) );
		Assert.AreEqual( "hello there", edit.SelectedText );
	}

	[TestMethod]
	public void TextScrollsToTheCaret()
	{
		var edit = Focused();
		edit.Text = new string( 'w', 200 );
		var right = edit.CursorRect;
		Assert.IsTrue( right.Left > 190 && right.Right <= 199, $"{right}" );
		Key( edit, KeyCode.Home );
		Assert.AreEqual( 2, edit.CursorRect.Left );
	}

	[TestMethod]
	public void SizesAreTheStylesheets()
	{
		Editor.Application.ReloadStyles();
		var edit = Show( new Edit() );
		Assert.AreEqual( (int)Theme.ControlHeight, edit.MinSizeLimit.Height );
		var font = TextFont.Default;
		Assert.AreEqual( 16 + 4 + font.WidthOf( "x" ) * 17, edit.QuerySizeHint().Width );

		var plain = Show( new Edit() );
		Assert.AreEqual( 16, plain.QuerySizeHint().Height, "14 for the text and one either side." );
		plain.SetStyles( "font-size: 20px; padding: 3px;" );
		Assert.AreEqual( 24 + 2 + 6, plain.QuerySizeHint().Height );
	}

	[TestMethod]
	public void ClearButtonShowsWithText()
	{
		var edit = Focused();
		edit.ClearButtonEnabled = true;
		var empty = edit.CursorRect;
		edit.Alignment = TextFlag.RightCenter;
		Assert.AreEqual( 197, edit.CursorRect.Left, 1 );

		Type( edit, "abc" );
		Assert.AreEqual( 197 - 26, edit.CursorRect.Left, 1 );
		Click( edit, new Vector2( 185, 12 ) );
		Assert.AreEqual( "", edit.Text );
		Assert.AreEqual( 197, edit.CursorRect.Left, 1 );
	}

	[TestMethod]
	public void InputMethodsComposeInIt()
	{
		var edit = Focused();
		var window = edit.GetWindow();
		Assert.IsTrue( WidgetInput.Composition( window, "に" ) );
		Assert.AreEqual( "", edit.Text );
		Assert.IsTrue( WidgetInput.CaretRect( window ) is { } caret && caret.Left > 8 );
		WidgetInput.Composition( window, "" );
		WidgetInput.Text( window, "日" );
		Assert.AreEqual( "日", edit.Text );

		edit.ReadOnly = true;
		Assert.IsFalse( WidgetInput.Composition( window, "に" ) );
		Assert.IsNull( WidgetInput.CaretRect( window ) );
	}

	[TestMethod]
	public void RightClickMenuShowsKeys()
	{
		var edit = Focused();
		edit.Text = "text";

		string Menu( bool enabled )
		{
			Press( edit.GetWindow(), 10, MouseButtons.Right );
			Release( edit.GetWindow(), 10, MouseButtons.Right );
			var menu = (Menu)WidgetInput.ActivePopup;
			var shown = string.Join( ", ", menu.GetAllOptionsRecursive().Select( x => x.Option ).Where( x => x.Enabled == enabled ).Select( x => $"{x.Label} {x.Keys}".Trim() ) );
			menu.Close();
			return shown;
		}

		Assert.AreEqual( "Select All Ctrl+A", Menu( true ) );
		Assert.AreEqual( "Undo Ctrl+Z, Redo Ctrl+Y, Cut Ctrl+X, Copy Ctrl+C, Paste Ctrl+V, Delete", Menu( false ) );

		Clipboard = "copied";
		edit.SelectAll();
		Assert.AreEqual( "Cut Ctrl+X, Copy Ctrl+C, Paste Ctrl+V, Delete, Select All Ctrl+A", Menu( true ) );
	}

	sealed class KeyList : Widget
	{
		public List<KeyCode> Keys = new();
		protected override void OnKeyPress( KeyEvent e ) => Keys.Add( e.Key );
	}

	[TestMethod]
	public void NavigationIsForwarded()
	{
		var edit = Focused();
		var list = Window( new KeyList() );
		edit.ForwardNavigationEvents = list;
		Key( edit, KeyCode.Up );
		Key( edit, KeyCode.Down );
		Key( edit, KeyCode.Left );
		CollectionAssert.AreEqual( new[] { KeyCode.Up, KeyCode.Down }, list.Keys );
	}

	[TestMethod]
	public void HistoryKeepsTheLatest()
	{
		var edit = Focused();
		edit.MaxHistoryItems = 2;
		foreach ( var text in new[] { "a", "b", "a", "c" } ) edit.AddHistory( text );
		var entries = (List<string>)typeof( LineEdit ).GetField( "historyEntries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic ).GetValue( edit );
		CollectionAssert.AreEqual( new[] { "a", "c" }, entries );
	}

	[TestMethod]
	public void HistoryAndAutoCompleteOpenAgain()
	{
		var edit = Focused();
		edit.MaxHistoryItems = 5;
		edit.AddHistory( "first" );
		edit.AddHistory( "second" );
		edit.SetAutoComplete( ( menu, text ) => menu.AddOption( text + "ed" ) );

		foreach ( var expected in new[] { "second", "second" } )
		{
			edit.Text = "";
			Key( edit, KeyCode.Up );
			WidgetInput.Frame();
			Assert.IsTrue( edit.HistoryVisible );
			Key( edit, KeyCode.Return );
			WidgetInput.Frame();
			Assert.AreEqual( expected, edit.Text );
			Assert.IsFalse( edit.HistoryVisible );
		}

		for ( var i = 0; i < 2; i++ )
		{
			edit.Text = "";
			Type( edit, "add" );
			WidgetInput.Frame();
			Assert.IsTrue( edit.AutoCompleteVisible );
			Key( edit, KeyCode.Down );
			WidgetInput.Frame();
			Key( edit, KeyCode.Return );
			WidgetInput.Frame();
			Assert.AreEqual( "added", edit.Text );
		}
	}
}
#endif
