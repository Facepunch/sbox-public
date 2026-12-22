#if PANEL_WIDGETS
using Editor;
using System;
using System.Linq;

namespace EditorTests.Widgets;

/// <summary>
/// The text, caret, selection and undo steps that everything with text in it shares.
/// </summary>
[TestClass, DoNotParallelize]
public class TextInputTests : ControlTest
{
	(TextDocument, TextInput) Make( string text, bool singleLine = false )
	{
		var document = new TextDocument { Text = text };
		var input = new TextInput( Window(), document ) { SingleLine = singleLine };
		document.Layout( new TextLook( TextFont.Default, Color.White, Color.White, 300, true, TextFlag.Left, 0 ) );
		return (document, input);
	}

	static void Press( TextInput input, KeyCode key, KeyboardModifiers modifiers = 0, string text = null )
		=> input.KeyPress( new KeyPress { Key = key, Modifiers = modifiers, Text = text } );

	[TestMethod]
	public void PositionsCountNewLines()
	{
		var document = new TextDocument { Text = "one\ntwo\r\n\nfour" };
		Assert.AreEqual( 4, document.Paragraphs.Count );
		Assert.AreEqual( "one\ntwo\n\nfour", document.Text );
		Assert.AreEqual( 13, document.Length );
		Assert.AreEqual( (0, 3), document.Locate( 3 ) );
		Assert.AreEqual( (1, 0), document.Locate( 4 ) );
		Assert.AreEqual( (2, 0), document.Locate( 8 ) );
		Assert.AreEqual( (3, 4), document.Locate( 100 ) );
		Assert.AreEqual( 9, document.StartOf( 3 ) );
		Assert.AreEqual( "e\nt", document.GetText( 2, 5 ) );
	}

	[TestMethod]
	public void ReplacingJoinsAndSplitsParagraphs()
	{
		var document = new TextDocument { Text = "one\ntwo\nthree" };
		document.Replace( 2, 9, TextDocument.FromText( "X" ) );
		Assert.AreEqual( "onXhree", document.Text );

		document.Replace( 2, 3, TextDocument.FromText( "a\nb\nc" ) );
		Assert.AreEqual( "ona\nb\nchree", document.Text );
		document.Replace( 0, document.Length, TextDocument.FromText( "" ) );
		Assert.AreEqual( "", document.Text );
		Assert.IsTrue( document.IsEmpty );
	}

	[TestMethod]
	public void ArrowsGoByCharacterAndWord()
	{
		var (_, input) = Make( "one two_x, 👍🏽e" );
		Press( input, KeyCode.Right, KeyboardModifiers.Ctrl );
		Assert.AreEqual( 4, input.Cursor );
		Press( input, KeyCode.Right, KeyboardModifiers.Ctrl );
		Assert.AreEqual( 9, input.Cursor, "Up to the comma." );
		Press( input, KeyCode.Right, KeyboardModifiers.Ctrl );
		Assert.AreEqual( 11, input.Cursor );
		Press( input, KeyCode.Right );
		Assert.AreEqual( 15, input.Cursor, "An emoji with its skin tone is one character." );
		Press( input, KeyCode.Left );
		Assert.AreEqual( 11, input.Cursor );
		Press( input, KeyCode.Left, KeyboardModifiers.Ctrl );
		Press( input, KeyCode.Left, KeyboardModifiers.Ctrl );
		Assert.AreEqual( 4, input.Cursor );
	}

	[TestMethod]
	public void ShiftSelectsAndArrowsCollapse()
	{
		var (_, input) = Make( "hello" );
		Press( input, KeyCode.Right );
		Press( input, KeyCode.Right, KeyboardModifiers.Shift );
		Press( input, KeyCode.Right, KeyboardModifiers.Shift );
		Assert.AreEqual( "el", input.SelectedText );
		Press( input, KeyCode.Left );
		Assert.AreEqual( 1, input.Cursor );
		Assert.IsFalse( input.HasSelection );

		Press( input, KeyCode.End, KeyboardModifiers.Shift );
		Assert.AreEqual( "ello", input.SelectedText );
		Press( input, KeyCode.A, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "hello", input.SelectedText );
	}

	[TestMethod]
	public void UpAndDownKeepTheirColumn()
	{
		var (document, input) = Make( "a long first line\nb\nanother long line" );
		input.MoveTo( 12 );
		var x = input.CaretRect.Left;

		Press( input, KeyCode.Down );
		Assert.AreEqual( 19, input.Cursor, "The end of the short line." );
		Press( input, KeyCode.Down );
		Assert.AreEqual( 2, document.Locate( input.Cursor ).Block );
		Assert.AreEqual( x, input.CaretRect.Left, 5 );
		Press( input, KeyCode.Down );
		Assert.AreEqual( document.Length, input.Cursor );
		Press( input, KeyCode.Home );
		Assert.AreEqual( 20, input.Cursor );
	}

	[TestMethod]
	public void WrappedLinesHaveTwoEnds()
	{
		var (document, input) = Make( string.Join( ' ', Enumerable.Repeat( "word", 40 ) ) );
		Assert.IsTrue( document.Paragraphs[0].LineCount > 2 );

		Press( input, KeyCode.End );
		var first = input.Cursor;
		Assert.IsTrue( first > 10 && first < document.Length );
		Assert.AreEqual( 0, input.CaretRect.Top, "Still on the first line." );
		Press( input, KeyCode.Down );
		Press( input, KeyCode.Home );
		Assert.IsTrue( Math.Abs( input.Cursor - first ) <= 1, $"{input.Cursor} {first}" );
		Assert.IsTrue( input.CaretRect.Top > 5 );
	}

	[TestMethod]
	public void TypingIsUndoneTogetherAndDeletingApart()
	{
		var (document, input) = Make( "" );
		foreach ( var c in "abc" ) Press( input, KeyCode.Unknown, text: c.ToString() );
		Press( input, KeyCode.Return );
		foreach ( var c in "de" ) Press( input, KeyCode.Unknown, text: c.ToString() );
		Assert.AreEqual( "abc\nde", document.Text );

		input.Undo();
		Assert.AreEqual( "abc\n", document.Text );
		input.Undo();
		Assert.AreEqual( "abc", document.Text );
		input.Undo();
		Assert.AreEqual( "", document.Text );
		Assert.IsFalse( input.CanUndo );

		input.Redo();
		input.Redo();
		input.Redo();
		Assert.AreEqual( "abc\nde", document.Text );
		Assert.AreEqual( 6, input.Cursor );

		Press( input, KeyCode.Backspace );
		Press( input, KeyCode.Backspace );
		Press( input, KeyCode.Backspace );
		Assert.AreEqual( "abc", document.Text );
		input.Undo();
		Assert.AreEqual( "abc\nde", document.Text );
		Assert.IsFalse( input.CanRedo && input.CanUndo && document.Text.Length == 0 );
	}

	[TestMethod]
	public void CutCopyAndPaste()
	{
		var (document, input) = Make( "one two" );
		input.Select( 0, 3 );
		Press( input, KeyCode.X, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "one", Clipboard );
		Assert.AreEqual( " two", document.Text );
		input.MoveTo( 4 );
		Press( input, KeyCode.V, KeyboardModifiers.Ctrl );
		Assert.AreEqual( " twoone", document.Text );
		Press( input, KeyCode.Z, KeyboardModifiers.Ctrl );
		Press( input, KeyCode.Z, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "one two", document.Text );
		Assert.AreEqual( "one", input.SelectedText, "What was selected is again." );
	}

	[TestMethod]
	public void ReadOnlyTextIsOnlySelected()
	{
		var (document, input) = Make( "one two" );
		input.Editable = false;
		Assert.IsFalse( input.KeyPress( new KeyPress { Key = KeyCode.B, Text = "b" } ) );
		Assert.IsFalse( input.KeyPress( new KeyPress { Key = KeyCode.Left } ) );
		Press( input, KeyCode.Backspace );
		Press( input, KeyCode.A, KeyboardModifiers.Ctrl );
		Press( input, KeyCode.X, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "one two", document.Text );
		Press( input, KeyCode.C, KeyboardModifiers.Ctrl );
		Assert.AreEqual( "one two", Clipboard );
	}

	[TestMethod]
	public void AltGrTypesAndShortcutsDont()
	{
		var (document, input) = Make( "" );
		Press( input, KeyCode.Q, KeyboardModifiers.Ctrl | KeyboardModifiers.Alt, "@" );
		Press( input, KeyCode.Q, KeyboardModifiers.Ctrl, "q" );
		Press( input, KeyCode.Q, KeyboardModifiers.Alt, "q" );
		Assert.AreEqual( "@", document.Text );
	}

	[TestMethod]
	public void CompositionIsShownButIsntText()
	{
		var (document, input) = Make( "ab" );
		input.MoveTo( 1 );
		var look = document.Look;
		var width = document.Width;

		input.Compose( "にほ" );
		document.Layout( look );
		Assert.AreEqual( "ab", document.Text );
		Assert.IsTrue( document.Width > width + 10 );
		Assert.IsTrue( input.CaretRect.Left > width, "After what's being composed." );

		input.Compose( "" );
		input.Insert( "日本", typed: true );
		document.Layout( look );
		Assert.AreEqual( "a日本b", document.Text );
	}

	[TestMethod]
	public void MarkupBecomesRunsAndParagraphs()
	{
		var paragraphs = TextMarkup.Parse( "<p>one <b>two</b><br>three</p><div style=\"color: #ff0000\">f&amp;r <a href=\"x:y\">link</a>&nbsp;</div>", TextFont.Default );
		Assert.AreEqual( 2, paragraphs.Count );
		Assert.AreEqual( "one two\u2028three", paragraphs[0].Text );
		Assert.AreEqual( "f&r link\u00a0", paragraphs[1].Text );
		Assert.AreEqual( Color.Red, paragraphs[1].FormatAt( 0 ).Color );
		Assert.AreEqual( "x:y", paragraphs[1].FormatAt( 4 ).Link );
		Assert.IsNull( paragraphs[1].FormatAt( 3 ).Link, "The space before a link isn't in it." );
		Assert.IsNull( paragraphs[1].FormatAt( 8 ).Link );
		Assert.IsNotNull( paragraphs[0].FormatAt( 4 ).FontWeight );

		var again = TextMarkup.Parse( TextMarkup.Write( paragraphs ), TextFont.Default );
		CollectionAssert.AreEqual( paragraphs.Select( x => x.Text ).ToArray(), again.Select( x => x.Text ).ToArray() );
		Assert.AreEqual( "x:y", again[1].FormatAt( 4 ).Link );
	}

	[TestMethod]
	[DataRow( "a < b and b > c", false )]
	[DataRow( "plain", false )]
	[DataRow( "List<string>", false )]
	[DataRow( "a <b>bold</b> move", true )]
	[DataRow( "one<br>two", true )]
	[DataRow( "<a href='x'>y</a>", true )]
	public void MarkupIsRecognized( string text, bool markup ) => Assert.AreEqual( markup, TextMarkup.IsMarkup( text ) );
}
#endif
