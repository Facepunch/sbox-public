#if PANEL_WIDGETS
using Editor;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class ComboBoxTests : ControlTest
{
	readonly List<string> _log = new();

	string Taken()
	{
		var log = string.Join( ' ', _log );
		_log.Clear();
		return log;
	}

	ComboBox Make( params string[] items )
	{
		var box = Show( new ComboBox() );
		box.ItemChanged += () => _log.Add( $"item:{box.CurrentIndex}" );
		box.TextChanged += () => _log.Add( $"text:{box.CurrentText}" );
		foreach ( var item in items ) box.AddItem( item, onSelected: () => _log.Add( $"on:{item}" ) );
		return box;
	}

	static ComboBoxList ListOf( ComboBox box ) => box.Children.OfType<ComboBoxList>().FirstOrDefault( x => x.IsValid && x.Visible );

	[TestMethod]
	public void FirstItemIsSelected()
	{
		var box = Make( "a", "b" );
		Assert.AreEqual( "item:0", Taken(), "Its action isn't there yet." );
		Assert.AreEqual( (0, "a", 2), (box.CurrentIndex, box.CurrentText, box.Count) );

		box.AddItem( "c", selected: true );
		Assert.AreEqual( 2, box.CurrentIndex );
		Taken();
		box.CurrentIndex = 1;
		Assert.AreEqual( "item:1 on:b", Taken() );
		box.CurrentIndex = 1;
		box.CurrentText = "none";
		Assert.AreEqual( "", Taken() );
		box.CurrentText = "a";
		Assert.AreEqual( "item:0 on:a", Taken() );
		Assert.IsTrue( box.TrySelectNamed( "b" ) );
		Assert.IsFalse( box.TrySelectNamed( "B" ) );
		Assert.IsNull( box.FindIndex( "z" ) );
		Taken();

		box.Clear();
		Assert.AreEqual( "item:-1", Taken() );
		Assert.AreEqual( (-1, "", 0), (box.CurrentIndex, box.CurrentText, box.Count) );
	}

	[TestMethod]
	public void PickingFromTheList()
	{
		var box = Make( "a", "b", "c" );
		Taken();
		Click( box, 10 );
		var list = ListOf( box );
		Assert.IsNotNull( list );
		Assert.AreEqual( new Vector2( 0, 24 ), list.Position );
		Assert.AreEqual( 200, list.Width );

		var row = list.Height / 3;
		Move( list, new Vector2( 10, row * 1.5f ) );
		Click( list, new Vector2( 10, row * 1.5f ) );
		Assert.AreEqual( "item:1 on:b", Taken() );
		Assert.IsNull( ListOf( box ) );
	}

	[TestMethod]
	public void PressingItAgainClosesTheList()
	{
		var box = Make( "a", "b" );
		Click( box, 10 );
		Assert.IsNotNull( ListOf( box ) );
		Click( box, 10 );
		Assert.IsNull( ListOf( box ) );
		Click( box, 10 );
		Assert.IsNotNull( ListOf( box ) );
		Click( box, new Vector2( 300, 280 ) );
		Assert.IsNull( ListOf( box ) );
		Click( box, 10 );
		Assert.IsNotNull( ListOf( box ) );
	}

	[TestMethod]
	public void KeysInTheList()
	{
		var box = Make( "apple", "banana", "blueberry" );
		box.AddItem( "beetroot", enabled: false );
		box.AddItem( "cherry" );
		box.Focus();
		Taken();

		Key( box, KeyCode.Space );
		var list = ListOf( box );
		Assert.IsNotNull( list );
		Key( list, KeyCode.Down );
		Assert.AreEqual( "", Taken(), "Nothing's picked yet." );
		Key( list, KeyCode.Return );
		Assert.AreEqual( "item:1 on:banana", Taken() );

		Key( box, KeyCode.F4 );
		Key( ListOf( box ), KeyCode.End );
		Key( ListOf( box ), KeyCode.Escape );
		Assert.IsNull( ListOf( box ) );
		Assert.AreEqual( "", Taken() );
		Assert.IsTrue( box.IsFocused );

		Key( box, KeyCode.Down );
		Key( box, KeyCode.Down );
		Assert.AreEqual( 4, box.CurrentIndex, "Past what's disabled." );
		Type( box, "b" );
		Assert.AreEqual( 1, box.CurrentIndex );
		Type( box, "b" );
		Assert.AreEqual( 2, box.CurrentIndex, "The next one with that letter." );
		Key( box, KeyCode.Home );
		Assert.AreEqual( 0, box.CurrentIndex );
	}

	[TestMethod]
	public void LongListsScroll()
	{
		var box = Make( Enumerable.Range( 0, 40 ).Select( x => $"item {x}" ).ToArray() );
		box.CurrentIndex = 30;
		Click( box, 10 );
		var list = ListOf( box );
		var bar = list.Children.OfType<ScrollBar>().Single( x => x.Visible );
		Assert.AreEqual( list.Height, bar.PageStep );
		Assert.IsTrue( bar.Value > 0 );

		Click( list, new Vector2( 10, list.Height - 3 ) );
		Assert.AreEqual( 30, box.CurrentIndex, "The one that was selected is at the bottom." );
	}

	[TestMethod]
	public void WheelStepsAndStopsAtTheEnds()
	{
		var box = Make( "a", "b", "c" );
		var window = box.GetWindow();
		Move( window, 10 );
		WidgetInput.MouseWheel( window, new Vector2( 0, -120 ), 0 );
		WidgetInput.MouseWheel( window, new Vector2( 0, -120 ), 0 );
		WidgetInput.MouseWheel( window, new Vector2( 0, -120 ), 0 );
		Assert.AreEqual( 2, box.CurrentIndex );
		WidgetInput.MouseWheel( window, new Vector2( 0, 120 ), 0 );
		Assert.AreEqual( 1, box.CurrentIndex );
	}

	[TestMethod]
	public void EditableTakesTyping()
	{
		var box = Make( "a", "b" );
		box.Editable = true;
		Taken();
		Assert.IsTrue( box.LineEdit.Visible );
		Assert.AreEqual( "a", box.CurrentText );

		box.Focus();
		Assert.IsTrue( box.IsFocused );
		Key( box, KeyCode.A, KeyboardModifiers.Ctrl );
		Type( box, "new" );
		Assert.AreEqual( "text:n text:ne text:new", Taken() );
		Assert.AreEqual( 0, box.CurrentIndex );

		Key( box, KeyCode.Return );
		Assert.AreEqual( 3, box.Count );
		Assert.AreEqual( (2, "new"), (box.CurrentIndex, box.CurrentText) );
		Key( box, KeyCode.Return );
		Assert.AreEqual( 3, box.Count, "No duplicates." );

		// Clicking the text doesn't drop the list down, the arrow does
		Click( box, new Vector2( 20, 12 ) );
		Assert.IsNull( ListOf( box ) );
		Assert.IsTrue( box.IsFocused );
		Click( box, new Vector2( 190, 12 ) );
		Assert.IsNotNull( ListOf( box ) );
	}

	[TestMethod]
	public void SizeIsTheWidestItem()
	{
		Editor.Application.ReloadStyles();
		var window = Window();
		var box = new ComboBox( window );
		box.AddItem( "short" );
		box.AddItem( "rather longer" );
		window.Show();

		var hint = box.QuerySizeHint();
		Assert.AreEqual( TextFont.Default.WidthOf( "rather longer" ) + 24 + 24, hint.Width );
		Assert.AreEqual( 16 + 6, hint.Height );
		Assert.AreEqual( (int)Theme.RowHeight + 6, box.MinSizeLimit.Height );

		box.AddItem( "much, much longer than anything there" );
		Assert.AreEqual( hint, box.QuerySizeHint(), "It doesn't grow once it's shown." );
	}
}
#endif
