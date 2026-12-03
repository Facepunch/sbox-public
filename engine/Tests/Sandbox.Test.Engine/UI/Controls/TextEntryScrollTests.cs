using Sandbox.UI;

namespace UITests.Controls;

/// <summary>
/// The horizontal scroll a single line text entry does to keep the caret visible. The caret
/// rect, the hit test and the drawn text all have to agree about where the text sits.
/// </summary>
[TestClass]
[DoNotParallelize] // Modifies UI System Global
public class TextEntryScrollTests
{
	bool previousRenderText;

	[TestInitialize]
	public void DisableTextTextures()
	{
		previousRenderText = TextBlock.ui_rendertext;
		TextBlock.ui_rendertext = false;
	}

	[TestCleanup]
	public void RestoreTextTextures()
	{
		TextBlock.ui_rendertext = previousRenderText;
	}

	const string LongText = "the quick brown fox jumps over the lazy dog and keeps on running";

	/// <summary>
	/// A narrow entry, so the text is much wider than the box and has to scroll.
	/// </summary>
	static TextEntry CreateNarrowEntry( string text )
	{
		var root = new RootPanel();
		root.PanelBounds = new Rect( 0, 0, 1000, 1000 );
		root.Style.Set( "flex-direction: row; align-items: flex-start;" );

		var entry = root.AddChild<TextEntry>();
		entry.Style.Set( "font-size: 16px; width: 120px; height: 24px;" );
		entry.Text = text;

		// Tick is what normally pushes this down to the label - a single line entry doesn't wrap
		entry.Children.OfType<Label>().First().Multiline = false;

		root.Layout();

		return entry;
	}

	static Label LabelOf( TextEntry entry ) => entry.Children.OfType<Label>().First();

	/// <summary>
	/// A multiline entry wraps at its edge rather than running past it - its label is pre-wrap, not
	/// pre, which never wraps. (Review and report boxes ran off the end once pre stopped wrapping.)
	/// </summary>
	[TestMethod]
	public void MultilineEntryWrapsAtItsEdge()
	{
		var root = new RootPanel();
		root.PanelBounds = new Rect( 0, 0, 1000, 1000 );
		root.Style.Set( "flex-direction: row; align-items: flex-start;" );

		var entry = root.AddChild<TextEntry>();
		entry.Multiline = true;
		entry.Style.Set( "font-size: 16px; width: 120px;" );
		entry.Text = LongText;

		try
		{
			root.Layout();

			var label = LabelOf( entry );
			Assert.AreEqual( WhiteSpace.PreWrap, label.Style.WhiteSpace );
			Assert.IsTrue( label.Box.Rect.Height > 16 * 2.5f, $"Expected several lines, got a label {label.Box.Rect.Height} tall" );
			Assert.IsTrue( label.Box.Rect.Width <= entry.Box.Rect.Width + 1, $"Label {label.Box.Rect.Width} wide ran past its {entry.Box.Rect.Width} wide entry" );
		}
		finally { root.Delete( true ); }
	}

	[TestMethod]
	public void CharacterHitTestCoversBothHalvesWhileScrolled()
	{
		var entry = CreateNarrowEntry( LongText );
		try
		{
			var label = LabelOf( entry );
			label.SetCaretPosition( label.TextLength );
			for ( int i = label.TextLength - 4; i < label.TextLength; i++ )
			{
				var start = label.GetCaretRect( i );
				var end = label.GetCaretRect( i + 1 );
				foreach ( var fraction in new[] { 0.25f, 0.75f } )
				{
					var point = new Vector2( start.Left + (end.Left - start.Left) * fraction, start.Center.y );
					Assert.AreEqual( i, label.GetCharacterAtScreenPosition( point ) );
				}
			}
			var last = label.GetCaretRect( label.TextLength );
			Assert.AreEqual( -1, label.GetCharacterAtScreenPosition( new Vector2( last.Left + 20, last.Center.y ) ) );
			Assert.AreEqual( -1, label.GetCharacterAtScreenPosition( new Vector2( last.Left, last.Top - 100 ) ) );
		}
		finally { entry.FindRootPanel().Delete( true ); }
	}

	[TestMethod]
	public void CaretAtStartIsVisible()
	{
		var entry = CreateNarrowEntry( LongText );
		var label = LabelOf( entry );

		label.SetCaretPosition( 0 );

		var caret = label.GetCaretRect( 0 );
		var box = label.Box.RectInner;

		Assert.IsTrue( caret.Left >= box.Left - 1, $"caret {caret.Left} is left of the box {box.Left}" );
		Assert.IsTrue( caret.Right <= box.Right + 1, $"caret {caret.Right} is right of the box {box.Right}" );
	}

	[TestMethod]
	public void CaretAtEndIsVisible()
	{
		var entry = CreateNarrowEntry( LongText );
		var label = LabelOf( entry );

		label.SetCaretPosition( label.TextLength );

		var caret = label.GetCaretRect( label.CaretPosition );
		var box = label.Box.RectInner;

		Assert.IsTrue( caret.Left >= box.Left - 1, $"caret {caret.Left} is left of the box {box.Left}" );
		Assert.IsTrue( caret.Right <= box.Right + 1, $"caret {caret.Right} is right of the box {box.Right}" );
	}

	/// <summary>
	/// Walking the caret through the whole text keeps it inside the box the entire way.
	/// </summary>
	[TestMethod]
	public void CaretStaysVisibleWalkingRight()
	{
		var entry = CreateNarrowEntry( LongText );
		var label = LabelOf( entry );

		label.SetCaretPosition( 0 );

		for ( int i = 0; i <= label.TextLength; i++ )
		{
			label.SetCaretPosition( i );

			var caret = label.GetCaretRect( i );
			var box = label.Box.RectInner;

			Assert.IsTrue( caret.Left >= box.Left - 1, $"caret {i} at {caret.Left} is left of the box {box.Left}" );
			Assert.IsTrue( caret.Right <= box.Right + 1, $"caret {i} at {caret.Right} is right of the box {box.Right}" );
		}
	}

	/// <summary>
	/// The caret rect and the hit test are inverses - clicking where the caret is drawn puts
	/// the caret back in the same place, scrolled or not.
	/// </summary>
	[TestMethod]
	public void CaretRectAndHitTestAgreeWhileScrolled()
	{
		var entry = CreateNarrowEntry( LongText );
		var label = LabelOf( entry );

		label.SetCaretPosition( label.TextLength );

		for ( int i = label.TextLength; i > label.TextLength - 5; i-- )
		{
			var caret = label.GetCaretRect( i );
			var hit = label.GetLetterAtScreenPosition( new Vector2( caret.Left + 1, caret.Center.y ) );

			Assert.AreEqual( i, hit, $"clicking the caret drawn for {i} should return {i}" );
		}
	}

	/// <summary>
	/// Clearing the text scrolls back to the start instead of leaving the old offset behind.
	/// </summary>
	[TestMethod]
	public void ClearingTextResetsScroll()
	{
		var entry = CreateNarrowEntry( LongText );
		var label = LabelOf( entry );

		label.SetCaretPosition( label.TextLength );

		entry.Text = "ab";
		label.SetCaretPosition( 0 );

		var caret = label.GetCaretRect( 0 );
		var box = label.Box.RectInner;

		Assert.IsTrue( caret.Left >= box.Left - 1, $"caret {caret.Left} is left of the box {box.Left}" );
		Assert.IsTrue( caret.Left <= box.Left + 2, $"caret {caret.Left} should sit at the start of the box {box.Left}" );
	}

	/// <summary>
	/// Text that fits in the box never scrolls - the first character stays at the left edge.
	/// </summary>
	[TestMethod]
	public void ShortTextNeverScrolls()
	{
		var entry = CreateNarrowEntry( "ab" );
		var label = LabelOf( entry );

		label.SetCaretPosition( 2 );

		var caret = label.GetCaretRect( 0 );
		var box = label.Box.RectInner;

		Assert.IsTrue( caret.Left <= box.Left + 2, $"caret {caret.Left} should sit at the start of the box {box.Left}" );
	}

	/// <summary>
	/// A multiline entry with more text than height scrolls vertically to follow the caret,
	/// which a single line entry never does.
	/// </summary>
	[TestMethod]
	public void MultilineScrollsVerticallyToTheCaret()
	{
		var root = new RootPanel();
		root.PanelBounds = new Rect( 0, 0, 1000, 1000 );
		root.Style.Set( "flex-direction: row; align-items: flex-start;" );

		var entry = root.AddChild<TextEntry>();
		entry.Multiline = true;
		entry.Style.Set( "font-size: 16px; width: 200px; height: 50px;" );
		entry.Text = "one\ntwo\nthree\nfour\nfive\nsix";

		var label = LabelOf( entry );
		label.Multiline = true;

		root.Layout();

		var box = label.Box.RectInner;

		label.SetCaretPosition( 0 );
		var top = label.GetCaretRect( 0 );
		Assert.IsTrue( top.Top >= box.Top - 1, $"first line caret {top.Top} is above the box {box.Top}" );

		label.SetCaretPosition( label.TextLength );
		var bottom = label.GetCaretRect( label.CaretPosition );
		Assert.IsTrue( bottom.Bottom <= box.Bottom + 1, $"last line caret {bottom.Bottom} is below the box {box.Bottom}" );

		// It really did scroll - the first line is now above the visible area
		var first = label.GetCaretRect( 0 );
		Assert.IsTrue( first.Top < box.Top, $"first line {first.Top} should have scrolled above the box {box.Top}" );
	}

	/// <summary>
	/// The label inside an entry is laid out the way the editor stylesheet does it - a row with
	/// centered items, so the label is sized by its content rather than by the entry. The entry
	/// is what clips, so that is what the scrolling has to fit the caret into.
	/// </summary>
	[TestMethod]
	public void ScrollsWhenTheLabelIsWiderThanTheEntry()
	{
		var root = new RootPanel();
		root.PanelBounds = new Rect( 0, 0, 1000, 1000 );
		root.Style.Set( "flex-direction: row; align-items: flex-start;" );

		var entry = root.AddChild<TextEntry>();
		entry.Style.Set( "font-size: 16px; width: 120px; height: 34px; flex-direction: row; align-items: center; overflow: hidden;" );
		entry.Text = LongText;

		var label = LabelOf( entry );
		label.Multiline = false;
		label.Style.Set( "align-self: center;" );

		root.Layout();

		label.SetCaretPosition( label.TextLength );

		var caret = label.GetCaretRect( label.CaretPosition );
		var box = entry.Box.RectInner;

		Assert.IsTrue( caret.Right <= box.Right + 1, $"caret {caret.Right} is outside the entry {box.Right}" );
	}

	/// <summary>
	/// Typing past the right edge scrolls to follow the caret. This is the path a user actually
	/// takes - the text grows under the caret rather than the caret moving through fixed text.
	/// </summary>
	[TestMethod]
	public void TypingPastTheEdgeScrolls()
	{
		var entry = CreateNarrowEntry( "" );
		var root = entry.FindRootPanel();
		var label = LabelOf( entry );

		entry.Style.Set( "flex-direction: row; align-items: center; justify-content: center; padding: 0 10px; overflow: hidden;" );
		label.Style.Set( "flex-grow: 1; overflow: hidden;" );
		root.Layout();

		try
		{
			foreach ( var c in LongText )
			{
				entry.OnKeyTyped( c );
				root.Layout();

				var caret = label.GetCaretRect( entry.CaretPosition );
				var view = entry.Box.RectInner;
				Assert.IsTrue( caret.Left >= view.Left && caret.Right <= view.Right, $"After typing '{entry.Text}', caret {caret} is outside {view}" );
			}

			Assert.IsTrue( label.GetCaretRect( 0 ).Left < entry.Box.RectInner.Left, "The start of the text should have scrolled out of view" );
		}
		finally
		{
			root.Delete( true );
		}
	}
}
