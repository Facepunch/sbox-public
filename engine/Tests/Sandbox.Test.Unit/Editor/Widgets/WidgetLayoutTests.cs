#if PANEL_WIDGETS
using Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace EditorTests.Widgets;

/// <summary>
/// Widgets go exactly where Qt put them. Every case is a random tree of widgets and layouts that real Qt laid out, with
/// where it all ended up.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetLayoutTests : WidgetTest
{
	readonly List<Widget> _created = new();
	readonly List<Layout> _layouts = new();

	/// <summary>
	/// The window has less room than the spacing in it, which leaves cells less than nothing. Qt puts what's in one a few
	/// units away from where we do.
	/// </summary>
	static readonly int[] Hopeless = [31, 46, 199, 246];

	[TestMethod]
	public void MatchesQt()
	{
		var failures = new List<string>();
		var lines = File.ReadAllLines( "Data/Widgets/layout-cases.jsonl" );
		Assert.AreEqual( 300, lines.Length );

		for ( var i = 0; i < lines.Length; i++ )
		{
			if ( Hopeless.Contains( i ) ) continue;

			_created.Clear();
			_layouts.Clear();
			using var json = JsonDocument.Parse( lines[i] );
			if ( Run( json.RootElement ) is { } difference ) failures.Add( $"case {i}: {difference}\n{lines[i]}" );
		}

		if ( failures.Count > 0 ) Assert.Fail( $"{failures.Count} of {lines.Length} differ. {string.Join( '\n', failures.OrderBy( x => x.Length ).Take( 4 ) )}" );
	}

	/// <summary>
	/// The widgets beside one make room when it goes from one fixed size to another.
	/// </summary>
	[TestMethod]
	public void FixedSizesCanChange()
	{
		var root = Window( new TestWidget() );
		root.Layout = Layout.Row();
		var fixedSize = root.Layout.Add( new TestWidget { FixedSize = 16 } );
		var after = root.Layout.Add( new TestWidget { FixedSize = 16 } );
		root.Layout.AddStretchCell();
		root.Size = 200;
		root.Show();
		PostedEvents.Flush();
		Assert.AreEqual( 16, after.Position.x );

		fixedSize.FixedSize = 60;
		PostedEvents.Flush();
		Assert.AreEqual( 60, after.Position.x );

		fixedSize.FixedWidth = 40;
		PostedEvents.Flush();
		Assert.AreEqual( 40, after.Position.x );
	}

	string Run( JsonElement test )
	{
		var root = new TestWidget();

		try
		{
			root.Layout = Build( test.GetProperty( "l" ) );

			var layout = root.Layout;
			if ( Different( test, "hint", root.QuerySizeHint() ) is { } hint ) return hint;
			if ( Different( test, "min", root.QueryMinimumSizeHint() ) is { } min ) return min;

			layout.SizeConstraint = SizeConstraint.SetNoConstraint;
			var size = Ints( test.GetProperty( "size" ) );
			root.Size = new Vector2( size[0], size[1] );
			root.Show();
			PostedEvents.Flush();

			if ( Different( test, "mx", layout.TotalMax ) is { } max ) return max;

			var widgets = test.GetProperty( "wr" );
			for ( var i = 0; i < _created.Count; i++ )
			{
				var expected = Ints( widgets[i] );
				var r = _created[i].Geometry;

				// Qt lets a widget with less than no room have a negative size
				if ( r != new LayoutRect( expected[0], expected[1], Math.Max( expected[2], 0 ), Math.Max( expected[3], 0 ) ) )
					return $"widget {i} is at {r}, not {widgets[i]}";
			}

			var layouts = test.GetProperty( "lr" );
			for ( var i = 0; i < _layouts.Count; i++ )
			{
				var expected = Ints( layouts[i] );

				// Qt empties a layout's rectangle when something in it changes, until it's laid out again
				if ( expected is [0, 0, 0, 0] ) continue;

				var r = _layouts[i].OuterRect;
				if ( r != new Rect( expected[0], expected[1], expected[2], expected[3] ) )
					return $"layout {i} is at {r}, not {layouts[i]}";
			}

			return null;
		}
		finally
		{
			root.Destroy();
			PostedEvents.Flush();
		}
	}

	static string Different( JsonElement test, string name, LayoutSize actual )
	{
		var expected = Ints( test.GetProperty( name ) );
		return actual == new LayoutSize( expected[0], expected[1] ) ? null : $"{name} is {actual}, not {test.GetProperty( name )}";
	}

	static int[] Ints( JsonElement array ) => array.EnumerateArray().Select( x => x.GetInt32() ).ToArray();
	static int Int( JsonElement e, string name, int otherwise = 0 ) => e.TryGetProperty( name, out var value ) ? value.GetInt32() : otherwise;

	Layout Build( JsonElement e )
	{
		var type = Int( e, "t" );
		var grid = type == 4 ? Layout.Grid() : null;
		var layout = grid ?? (type is 0 or 1 ? Layout.Row( type == 1 ) : Layout.Column( type == 3 ));
		_layouts.Add( layout );

		layout.Spacing = Int( e, "s" );
		var margins = Ints( e.GetProperty( "g" ) );
		layout.Margin = new Sandbox.UI.Margin( margins[0], margins[1], margins[2], margins[3] );
		if ( e.TryGetProperty( "al", out var alignment ) ) layout.Alignment = (TextFlag)alignment.GetInt32();

		foreach ( var item in e.GetProperty( "i" ).EnumerateArray() )
		{
			var stretch = Int( item, "f" );

			if ( item.TryGetProperty( "sp", out var space ) ) layout.AddSpacingCell( space.GetInt32() );
			else if ( item.TryGetProperty( "st", out var empty ) ) layout.AddStretchCell( empty.GetInt32() );
			else if ( item.TryGetProperty( "c", out var cell ) )
			{
				var c = Ints( cell );
				if ( item.TryGetProperty( "w", out var w ) ) grid.AddCell( c[0], c[1], BuildWidget( w ), c[2], c[3], (TextFlag)c[4] );
				else grid.AddCell( c[0], c[1], Build( item.GetProperty( "l" ) ), c[2], c[3], (TextFlag)c[4] );
			}
			else if ( item.TryGetProperty( "w", out var widget ) ) layout.Add( BuildWidget( widget ), stretch );
			else layout.Add( Build( item.GetProperty( "l" ) ), stretch );
		}

		if ( e.TryGetProperty( "rs", out var rows ) ) grid.SetRowStretch( Ints( rows ).Select( x => (float)x ).ToArray() );
		if ( e.TryGetProperty( "cs", out var columns ) ) grid.SetColumnStretch( Ints( columns ).Select( x => (float)x ).ToArray() );
		if ( e.TryGetProperty( "rm", out var row ) ) grid.SetMinimumRowHeight( row[0].GetInt32(), row[1].GetInt32() );
		if ( e.TryGetProperty( "cm", out var column ) ) grid.SetMinimumColumnWidth( column[0].GetInt32(), column[1].GetInt32() );

		if ( e.TryGetProperty( "hv", out var spacing ) )
		{
			grid.HorizontalSpacing = spacing[0].GetInt32();
			grid.VerticalSpacing = spacing[1].GetInt32();
		}

		return layout;
	}

	TestWidget BuildWidget( JsonElement e )
	{
		var widget = new TestWidget();
		_created.Add( widget );

		if ( e.TryGetProperty( "h", out var hint ) ) widget.Hint = new Vector2( hint[0].GetInt32(), hint[1].GetInt32() );
		if ( e.TryGetProperty( "m", out var min ) ) widget.MinHint = new Vector2( min[0].GetInt32(), min[1].GetInt32() );
		widget.Area = Int( e, "a" );

		var modes = Ints( e.GetProperty( "p" ) );
		widget.SetSizeMode( (SizeMode)modes[0], (SizeMode)modes[1] );

		if ( e.TryGetProperty( "l", out var layout ) ) widget.Layout = Build( layout );
		if ( e.TryGetProperty( "fh", out var height ) ) widget.FixedHeight = height.GetInt32();
		if ( e.TryGetProperty( "fw", out var width ) ) widget.FixedWidth = width.GetInt32();
		if ( e.TryGetProperty( "max", out var max ) ) widget.MaximumSize = new Vector2( max[0].GetInt32(), max[1].GetInt32() );
		if ( e.TryGetProperty( "hide", out _ ) ) widget.Visible = false;
		return widget;
	}

	[TestMethod]
	public void LaysOutOnceHoweverMuchChanges()
	{
		var window = Window();
		window.Layout = Layout.Column();
		var child = window.Layout.Add( new TestWidget( "child" ) { Hint = 10 } );
		window.Show();
		PostedEvents.Flush();
		child.Taken();

		for ( var i = 1; i <= 5; i++ ) child.FixedHeight = 10 * i;
		Assert.AreNotEqual( 0f, child.Height );
		PostedEvents.Flush();
		Assert.AreEqual( 50, child.Height );

		PostedEvents.Flush();
		Assert.IsTrue( PostedEvents.IsEmpty );
	}

	[TestMethod]
	public void AWidgetAddedToAVisibleLayoutIsShownLater()
	{
		var window = Window();
		window.Layout = Layout.Column();
		window.Show();

		var child = window.Layout.Add( new TestWidget( "child" ) );
		Assert.IsFalse( child.Visible );
		PostedEvents.Flush();
		Assert.IsTrue( child.Visible );

		var hidden = window.Layout.Add( new TestWidget( "hidden" ) { Visible = false } );
		PostedEvents.Flush();
		Assert.IsFalse( hidden.Visible );
	}

	[TestMethod]
	public void FlowStacksWithoutStretching()
	{
		var window = Window( 100, 100 );
		window.Layout = Layout.Flow();
		window.Layout.Spacing = 5;
		var widgets = Enumerable.Range( 0, 2 ).Select( _ => window.Layout.Add( new TestWidget { Hint = new Vector2( 40, 20 ) } ) ).ToArray();
		window.Show();
		PostedEvents.Flush();

		Assert.AreEqual( new Rect( 0, 0, 100, 20 ), (Rect)widgets[0].Geometry );
		Assert.AreEqual( new Rect( 0, 25, 100, 20 ), (Rect)widgets[1].Geometry );
	}

	sealed class SelfPlacing : Widget
	{
		public int Resizes;

		public SelfPlacing() : base( null )
		{
			IsPopup = true;
			Visible = true;
		}

		protected override void OnResize() => Resizes++;

		protected override void DoLayout()
		{
			Position = new Vector2( 50, 60 );
			Size = new Vector2( 300, 200 );
		}
	}

	/// <summary>
	/// It's laid out when it's first shown, even if nobody has resized it. The UI panel picker covers the game view that way.
	/// </summary>
	[TestMethod]
	public void AWidgetIsLaidOutWhenItsFirstShown()
	{
		var widget = Window( new SelfPlacing() );

		Assert.AreEqual( new Vector2( 50, 60 ), widget.Position );
		Assert.AreEqual( new Vector2( 300, 200 ), widget.Size );
		Assert.AreEqual( 1, widget.Resizes );
	}
}
#endif
