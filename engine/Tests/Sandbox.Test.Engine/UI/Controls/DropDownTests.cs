using Sandbox.UI;
using System;
using System.Collections.Generic;
using static UITests.UiTesting;

namespace UITests.Controls;

/// <summary>
/// Covers selection, empty values, opening and closing.
/// </summary>
[TestClass]
[DoNotParallelize]
public class DropDownTests
{
	/// <summary>
	/// A row in an open popup still represents its original option after the list refreshes.
	/// </summary>
	[TestMethod]
	public void SelectingAfterOptionsRefreshKeepsClickedValue()
	{
		ThreadSafe.MarkMainThread();
		var root = CreateRoot();
		try
		{
			var dropdown = root.AddChild<DropDown>();
			var option = new Option( "One", 1 );
			dropdown.Options = [option];
			dropdown.Open();
			var row = root.Children.OfType<Popup>().Single().Children.OfType<Button>().Single();

			dropdown.Options = [new Option( "Two", 2 )];
			string changed = null;
			dropdown.ValueChanged = value => changed = value;
			row.DispatchEventImmediate( new MousePanelEvent( "onclick", row, "mouseleft" ) );

			Assert.AreSame( option, dropdown.Selected );
			Assert.AreEqual( 1, dropdown.Value );
			Assert.AreEqual( "One", dropdown.Text );
			Assert.AreEqual( "1", changed );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Clicking the selected preset reapplies it, while assigning Selected remains idempotent.
	/// </summary>
	[TestMethod]
	public void ClickingSelectedOptionNotifiesOnce()
	{
		ThreadSafe.MarkMainThread();
		var root = CreateRoot();
		try
		{
			var dropdown = root.AddChild<DropDown>();
			var id = Guid.NewGuid();
			var option = new Option( "Preset *", id );
			dropdown.Options = [option];
			dropdown.Value = id;
			var callbacks = 0;
			dropdown.ValueChanged = value =>
			{
				Assert.AreEqual( id.ToString(), value );
				callbacks++;
			};

			dropdown.Selected = option;
			Assert.AreEqual( 0, callbacks );

			dropdown.Open();
			var popup = root.Children.OfType<Popup>().Single();
			var row = popup.Children.OfType<Button>().Single();
			row.DispatchEventImmediate( new MousePanelEvent( "onclick", row, "mouseleft" ) );
			Assert.AreEqual( 1, callbacks );
			Assert.AreEqual( id, dropdown.Selected.Value );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Binding missing font values stays unselected and an explicit empty option need not be first.
	/// </summary>
	[TestMethod]
	public void EmptyValuesOnlyMatchEmptyOptions()
	{
		ThreadSafe.MarkMainThread();
		var dropdown = new DropDown();
		try
		{
			dropdown.Options = [new Option( "Arial", "Arial" )];
			Assert.IsNull( dropdown.Value );
			Assert.IsNull( dropdown.Selected );

			dropdown.Value = "";
			Assert.AreEqual( "", dropdown.Value );
			Assert.IsNull( dropdown.Selected );
			Assert.AreEqual( "", dropdown.Text );

			var empty = new Option( "Default", "" );
			dropdown.Options = [new Option( "Arial", "Arial" ), empty];
			Assert.AreSame( empty, dropdown.Selected );
			Assert.AreEqual( "", dropdown.Value );
		}
		finally
		{
			dropdown.Delete( true );
		}
	}

	/// <summary>
	/// Pressing an open dropdown closes it instead of the press dismissing it and the click reopening it.
	/// </summary>
	[TestMethod]
	public void PressingOpenDropDownClosesIt()
	{
		ThreadSafe.MarkMainThread();
		var root = CreateRoot();
		try
		{
			var dropdown = root.AddChild<DropDown>();
			dropdown.Options = [new Option( "One", 1 )];
			dropdown.Open();
			var popup = root.Children.OfType<Popup>().Single();

			BasePopup.CloseAll( dropdown );
			Assert.IsFalse( popup.IsDeleting );

			dropdown.DispatchEventImmediate( new MousePanelEvent( "onclick", dropdown, "mouseleft" ) );
			Assert.IsTrue( popup.IsDeleting || !popup.IsValid );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Options are built only when the list opens, not on parameter updates, while caller options are set.
	/// </summary>
	[TestMethod]
	public void BuildOptionsRunsOnlyWhenOpening()
	{
		ThreadSafe.MarkMainThread();
		var root = CreateRoot();
		try
		{
			var builds = 0;
			var dropdown = root.AddChild<DropDown>();
			dropdown.BuildOptions = () =>
			{
				builds++;
				return [new Option( "One", 1 ), new Option( "Two", 2 )];
			};
			dropdown.Options = [new Option( "Two", 2 )];
			dropdown.Value = 2;
			root.TickInternal();
			Assert.AreEqual( 0, builds );
			Assert.AreEqual( "Two", dropdown.Text );

			dropdown.Open();
			Assert.AreEqual( 1, builds );
			Assert.AreEqual( 2, root.Children.OfType<Popup>().Single().Children.OfType<Button>().Count() );

			var popup = root.Children.OfType<Popup>().Single();
			var row = popup.Children.OfType<Button>().First();
			row.DispatchEventImmediate( new MousePanelEvent( "onclick", row, "mouseleft" ) );
			dropdown.Options = [new Option( "One", 1 )];
			dropdown.ParametersChanged( false );
			root.TickInternal();
			Assert.AreEqual( 1, builds );
			Assert.AreEqual( "One", dropdown.Text );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Without caller options, parameter updates build the options so the value keeps a current label.
	/// </summary>
	[TestMethod]
	public void BuildOptionsLabelsValueWithoutCallerOptions()
	{
		ThreadSafe.MarkMainThread();
		var root = CreateRoot();
		try
		{
			var builds = 0;
			List<Option> current = [new Option( "One", 1 ), new Option( "Two", 2 )];
			var dropdown = root.AddChild<DropDown>();
			dropdown.BuildOptions = () =>
			{
				builds++;
				return current;
			};
			dropdown.Value = 2;
			root.TickInternal();
			Assert.AreEqual( 1, builds );
			Assert.AreEqual( "Two", dropdown.Text );

			current = [new Option( "Three", 3 )];
			dropdown.Value = 3;
			dropdown.ParametersChanged( false );
			root.TickInternal();
			Assert.AreEqual( 2, builds );
			Assert.AreEqual( "Three", dropdown.Text );
		}
		finally
		{
			root.Delete( true );
		}
	}
}
