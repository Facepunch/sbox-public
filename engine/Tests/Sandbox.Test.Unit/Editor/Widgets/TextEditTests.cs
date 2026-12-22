#if PANEL_WIDGETS
using Editor;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class TextEditTests : ControlTest
{
	[TestMethod]
	public void TypingInLines()
	{
		var edit = Show( new TextEdit(), 200, 100 );
		edit.Focus();
		string changed = null;
		edit.TextChanged = x => changed = x;

		Type( edit, "ab" );
		Key( edit, KeyCode.Return );
		Key( edit, KeyCode.Tab );
		Type( edit, "c" );
		Assert.AreEqual( "ab\n\tc", edit.PlainText );
		Assert.AreEqual( edit.PlainText, changed );
		Assert.IsTrue( edit.IsFocused, "Tab is typed." );
		Key( edit, KeyCode.Z, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "ab\n", edit.PlainText );
	}

	[TestMethod]
	public void FirstLinesGoWhenThereAreTooMany()
	{
		var edit = Show( new TextEdit { MaximumBlockCount = 3, Editable = false }, 200, 100 );
		foreach ( var i in Enumerable.Range( 0, 3 ) ) edit.AppendPlainText( $"line {i}" );
		using var cursor = edit.GetCursorAtBlock( 2 );
		edit.AppendHtml( "<div>line <b>3</b></div>" );

		Assert.AreEqual( "line 1\nline 2\nline 3", edit.PlainText );
		Assert.AreEqual( 1, cursor.BlockNumber, "Still on its line." );
	}

	[TestMethod]
	public void StaysAtTheEndWhenItWasThere()
	{
		var edit = Show( new TextEdit { Editable = false }, 200, 100 );
		for ( var i = 0; i < 50; i++ ) edit.AppendPlainText( $"line {i}" );

		var bar = edit.VerticalScrollbar;
		Assert.IsTrue( bar.Visible );
		Assert.IsTrue( bar.Maximum > 300 );
		Assert.AreEqual( bar.Maximum, bar.Value );

		bar.Value = 50;
		edit.AppendPlainText( "more" );
		Assert.AreEqual( 50, bar.Value );
		edit.ScrollToBottom();
		Assert.AreEqual( bar.Maximum, bar.Value );

		using var last = edit.GetCursorAtPosition( new Vector2( 20, 90 ) );
		Assert.AreEqual( 50, last.BlockNumber );
	}

	[TestMethod]
	public void LinesInViewStayPutWhenTheFirstGo()
	{
		var edit = Show( new TextEdit { Editable = false, MaximumBlockCount = 50 }, 200, 100 );
		for ( var i = 0; i < 50; i++ ) edit.AppendPlainText( $"line {i}" );

		edit.VerticalScrollbar.Value = 140;
		edit.AppendPlainText( "more" );
		Assert.AreEqual( 126, edit.VerticalScrollbar.Value );
	}

	[TestMethod]
	public void AddedToWhileHiddenItOpensAtTheEnd()
	{
		var window = Window( 200, 100 );
		var edit = new TextEdit( window ) { Size = new Vector2( 200, 100 ) };
		for ( var i = 0; i < 50; i++ ) edit.AppendPlainText( $"line {i}" );
		window.Show();
		PostedEvents.Flush();
		Assert.IsTrue( edit.VerticalScrollbar.Maximum > 300 );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum, edit.VerticalScrollbar.Value );

		window.Hide();
		edit.Clear();
		for ( var i = 0; i < 40; i++ ) edit.AppendPlainText( $"line {i}" );
		window.Show();
		PostedEvents.Flush();
		Assert.IsTrue( edit.VerticalScrollbar.Maximum > 200 );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum, edit.VerticalScrollbar.Value, "Filled again while hidden." );
	}

	/// <summary>
	/// What the console does when the last line repeats.
	/// </summary>
	[TestMethod]
	public void LastLineIsRewritten()
	{
		var edit = Show( new TextEdit { Editable = false }, 200, 100 );
		for ( var i = 0; i < 30; i++ ) edit.AppendHtml( $"<div>line {i}</div>" );

		for ( var i = 0; i < 2; i++ )
		{
			using ( var cursor = edit.GetCursorAtBlock( 29 ) )
			{
				cursor.SelectBlockUnderCursor();
				Assert.IsTrue( cursor.HasSelection );
				cursor.RemoveSelectedText();
				cursor.DeleteChar();
			}

			edit.AppendHtml( "<div>again</div>" );
		}

		Assert.IsTrue( edit.PlainText.EndsWith( "line 28\nagain" ), edit.PlainText );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum, edit.VerticalScrollbar.Value );

		edit.Clear();
		edit.AppendHtml( "<div>only</div>" );
		using var first = edit.GetCursorAtBlock( 0 );
		first.SelectBlockUnderCursor();
		Assert.AreEqual( "only", first.SelectedText );
		first.RemoveSelectedText();
		first.DeleteChar();
		edit.AppendHtml( "<div>new</div>" );
		Assert.AreEqual( "new", edit.PlainText );
	}

	[TestMethod]
	public void LinksAreFoundByPosition()
	{
		var edit = Show( new TextEdit { Editable = false, LinksClickable = true }, 300, 100 );
		edit.AppendPlainText( "first" );
		edit.AppendHtml( "<div><a href=\"arg:1\">link</a> and more</div>" );

		using var cursor = edit.GetCursorAtBlock( 1 );
		var at = edit.GetCursorRect( cursor ).Center + new Vector2( 6, 0 );
		Assert.AreEqual( "arg:1", edit.GetAnchorAt( at ) );
		Assert.AreEqual( "", edit.GetAnchorAt( at + new Vector2( 60, 0 ) ) );
		Assert.AreEqual( "", edit.GetAnchorAt( new Vector2( 6, 6 ) ) );

		Move( edit.GetWindow(), at );
		Assert.AreEqual( CursorShape.Finger, edit.GetEffectiveCursor( out _ ) );
		Move( edit.GetWindow(), at + new Vector2( 60, 0 ) );
		Assert.AreEqual( CursorShape.IBeam, edit.GetEffectiveCursor( out _ ) );
	}

	[TestMethod]
	public void SelectingWithTheMouseAndCopying()
	{
		var edit = Show( new TextEdit { ReadOnly = true }, 300, 100 );
		edit.PlainText = "one two\nthree";
		Assert.IsFalse( edit.Editable );

		var window = edit.GetWindow();
		Press( window, new Vector2( 5, 8 ) );
		Move( window, new Vector2( 200, 90 ) );
		Release( window, new Vector2( 200, 90 ) );
		Key( edit, KeyCode.C, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "one two\nthree", Clipboard );

		Click( edit, new Vector2( 6, 8 ), doubleClick: true );
		using var cursor = edit.GetTextCursor();
		Assert.AreEqual( "one", cursor.SelectedText );
	}

	[TestMethod]
	public void CursorsChangeTextElsewhere()
	{
		var edit = Show( new TextEdit(), 300, 100 );
		edit.PlainText = "one\ntwo\nthree";
		using var caret = edit.GetTextCursor();
		caret.Position = 9;
		edit.SetTextCursor( caret );

		using var cursor = edit.GetCursorAtBlock( 1 );
		Assert.AreEqual( (4, 1, 0), (cursor.Position, cursor.BlockNumber, cursor.ColumnNumber) );
		cursor.InsertText( "x " );
		Assert.AreEqual( "one\nx two\nthree", edit.PlainText );
		Assert.AreEqual( 6, cursor.Position );

		using var after = edit.GetTextCursor();
		Assert.AreEqual( 11, after.Position, "The caret is still where it was in its text." );
	}

	[TestMethod]
	public void PageKeysScrollWhatCantBeEdited()
	{
		var edit = Show( new TextEdit { Editable = false }, 200, 100 );
		for ( var i = 0; i < 50; i++ ) edit.AppendPlainText( $"line {i}" );
		edit.Focus();

		Key( edit, KeyCode.Home );
		Assert.AreEqual( 0, edit.VerticalScrollbar.Value );
		Key( edit, KeyCode.Down );
		Assert.AreEqual( 14, edit.VerticalScrollbar.Value );
		Key( edit, KeyCode.End );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum, edit.VerticalScrollbar.Value );
		WidgetInput.MouseMoved( edit.GetWindow(), new Vector2( 20, 20 ), 0 );
		WidgetInput.MouseWheel( edit.GetWindow(), new Vector2( 0, 120 ), 0 );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum - 42, edit.VerticalScrollbar.Value );
	}

	[TestMethod]
	public void TheCaretIsKeptInView()
	{
		var edit = Show( new TextEdit(), 200, 100 );
		edit.PlainText = string.Join( '\n', Enumerable.Range( 0, 50 ) );
		edit.Focus();
		Assert.AreEqual( 0, edit.VerticalScrollbar.Value );
		Key( edit, KeyCode.End, KeyboardModifiers.Ctrl );
		Assert.AreEqual( edit.VerticalScrollbar.Maximum, edit.VerticalScrollbar.Value );
		Key( edit, KeyCode.Home, KeyboardModifiers.Ctrl );
		Assert.AreEqual( 0, edit.VerticalScrollbar.Value );
	}
}
#endif
