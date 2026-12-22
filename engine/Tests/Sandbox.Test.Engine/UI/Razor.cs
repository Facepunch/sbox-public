using Sandbox.Engine;
using Sandbox.UI;

namespace UITests;

[TestClass]
[DoNotParallelize] // Modfiies UI System Global
public partial class RazorTest
{
	void PanelShouldHaveOneGeneratedChild( Panel panel )
	{
		panel.TickInternal();

		Assert.AreEqual( 1, panel.Children.Count() );

		panel.TickInternal();

		Assert.AreEqual( 1, panel.Children.Count() );

		panel.ClearRenderTree();
		GlobalContext.Current.UISystem.RunDeferredDeletion();

		Assert.AreEqual( 0, panel.Children.Count() );
	}

	[TestMethod]
	public void SimpleWithContent()
	{
		var panel = new TestComponents.SimpleWithContent();
		Assert.AreEqual( 0, panel.Children.Count() );
		PanelShouldHaveOneGeneratedChild( panel );
	}

	[TestMethod]
	public void SimpleWithMarkup()
	{
		var panel = new TestComponents.SimpleWithMarkup();
		PanelShouldHaveOneGeneratedChild( panel );
	}

	[TestMethod]
	public void RefAttribute()
	{
		var panel = new TestComponents.RefAttribute();
		Assert.AreEqual( 0, panel.Children.Count() );
		Assert.IsNull( panel.MyReferencedElement );
		Assert.IsNull( panel.MyReferencedMarkup );

		// should detect and fill out refs
		panel.InternalRenderTree();

		Assert.IsNotNull( panel.MyReferencedElement );
		Assert.IsNotNull( panel.MyReferencedMarkup );
		Assert.AreEqual( 2, panel.Children.Count() );

		// hide the first element
		panel.ShowFirstElement = false;
		panel.InternalRenderTree();
		GlobalContext.Current.UISystem.RunDeferredDeletion();

		// reference should become null now - because it's no longer visible
		Assert.IsNull( panel.MyReferencedElement );
		Assert.IsNotNull( panel.MyReferencedMarkup );
		Assert.AreEqual( 1, panel.Children.Count() );
	}

	/// <summary>
	/// When switching elements on and off, they should all
	/// remain in the correct order.
	/// </summary>
	[TestMethod]
	public void SiblingOrder()
	{
		Panel two;
		var panel = new TestComponents.SiblingOrder();
		Assert.AreEqual( 0, panel.Children.Count() );

		two = panel.Children.FirstOrDefault( x => x.ElementName == "two" );
		Assert.IsNull( panel.One );
		Assert.IsNull( panel.Three );

		panel.TickInternal();

		two = panel.Children.FirstOrDefault( x => x.ElementName == "two" );
		Assert.AreEqual( 1, panel.Children.Count() );
		Assert.IsNull( panel.One );
		Assert.IsNotNull( panel.Three );
		Assert.AreEqual( 0, panel.Three.SiblingIndex );

		panel.ShowFirstItem = true;
		panel.InternalRenderTree();

		two = panel.Children.FirstOrDefault( x => x.ElementName == "two" );
		Assert.AreEqual( 2, panel.Children.Count() );
		Assert.IsNotNull( panel.One );
		Assert.IsNotNull( panel.Three );
		Assert.AreEqual( 0, panel.One.SiblingIndex );
		Assert.AreEqual( 1, panel.Three.SiblingIndex );

		panel.ShowMiddleItem = true;
		panel.InternalRenderTree();

		two = panel.Children.FirstOrDefault( x => x.ElementName == "two" );
		Assert.AreEqual( 3, panel.Children.Count() );
		Assert.IsNotNull( panel.One );
		Assert.IsNotNull( panel.Three );
		Assert.AreEqual( 0, panel.One.SiblingIndex );
		Assert.AreEqual( 1, two.SiblingIndex );
		Assert.AreEqual( 2, panel.Three.SiblingIndex );

		panel.ShowFirstItem = false;
		panel.InternalRenderTree();
		GlobalContext.Current.UISystem.RunDeferredDeletion();

		two = panel.Children.FirstOrDefault( x => x.ElementName == "two" );
		Assert.AreEqual( 2, panel.Children.Count() );
		Assert.IsNull( panel.One );
		Assert.IsNotNull( panel.Three );
		Assert.AreEqual( 0, two.SiblingIndex );
		Assert.AreEqual( 1, panel.Three.SiblingIndex );
	}

	[TestMethod]
	public void TreeCreate()
	{
		var panel = new TestComponents.StopwatchPanel();
		Assert.AreEqual( 0, panel.Children.Count() );

		panel.InternalRenderTree();

		Assert.AreEqual( 11, panel.Children.Count() );

		panel.InternalRenderTree();

		Assert.AreEqual( 11, panel.Children.Count() );

		panel.ClearRenderTree();
		GlobalContext.Current.UISystem.RunDeferredDeletion();

		Assert.AreEqual( 0, panel.Children.Count() );
	}


	[TestMethod]
	public void PanelInstancing()
	{
		var panel = new TestComponents.ComponentUser();
		Assert.AreEqual( 0, panel.Children.Count() );

		Assert.AreEqual( 0, panel.CallbackCalls );
		panel.InternalRenderTree();

		Assert.AreEqual( 0, panel.CallbackCalls );
		Assert.AreEqual( 6, panel.Children.Count() );

		{
			var p = panel.Children.First();
			Assert.IsInstanceOfType( p, typeof( TestComponents.Icon ) );
			Assert.AreEqual( "One", (p as TestComponents.Icon).Title );
		}

		foreach ( var icon in panel.Children.OfType<TestComponents.Icon>() )
		{
			icon.TriggerCallback();
		}

		Assert.AreEqual( 2, panel.CallbackCalls );
		panel.InternalRenderTree();
		Assert.AreEqual( 2, panel.CallbackCalls );
		panel.InternalRenderTree();
		Assert.AreEqual( 2, panel.CallbackCalls );

		foreach ( var icon in panel.Children.OfType<TestComponents.Icon>() )
		{
			icon.TriggerCallback();
		}

		Assert.AreEqual( 4, panel.CallbackCalls );

		panel.ClearRenderTree();
		GlobalContext.Current.UISystem.RunDeferredDeletion();
		Assert.AreEqual( 0, panel.Children.Count() );

		Assert.AreEqual( 4, panel.CallbackCalls );
	}

	[TestMethod]
	public void RootPanel()
	{
		var panel = new TestComponents.RootPanel();
		Assert.AreEqual( 0, panel.Children.Count() );

		panel.InternalRenderTree();

		// no children because we just applied shit to the root panel
		Assert.AreEqual( 0, panel.Children.Count() );

		panel.ClearRenderTree();

		Assert.AreEqual( 0, panel.Children.Count() );
		Assert.IsTrue( panel.IsValid );
	}

	[TestMethod]
	public void Bind()
	{
		var panel = new TestComponents.Bind();
		Assert.AreEqual( 0, panel.Children.Count() );

		panel.InternalRenderTree();

		Assert.IsNotNull( panel.TargetPanel );
		Assert.AreEqual( "Poops", panel.TargetPanel.ElementName );
		Assert.AreEqual( "Poops", panel.PanelName );

		panel.InternalTreeBinds();

		Assert.IsNotNull( panel.TargetPanel );
		Assert.AreEqual( "Poops", panel.TargetPanel.ElementName );
		Assert.AreEqual( "Poops", panel.PanelName );

		panel.PanelName = "One";

		panel.InternalTreeBinds();

		Assert.IsNotNull( panel.TargetPanel );
		Assert.AreEqual( "One", panel.PanelName );
		Assert.AreEqual( "One", panel.TargetPanel.ElementName );

		panel.InternalTreeBinds();

		Assert.IsNotNull( panel.TargetPanel );
		Assert.AreEqual( "One", panel.PanelName );
		Assert.AreEqual( "One", panel.TargetPanel.ElementName );

		panel.TargetPanel.ElementName = "Two";

		panel.InternalTreeBinds();

		Assert.IsNotNull( panel.TargetPanel );
		Assert.AreEqual( "Two", panel.PanelName );
		Assert.AreEqual( "Two", panel.TargetPanel.ElementName );

	}

	/// <summary>
	/// Mirrors generated razor for <![CDATA[ <label>@Text</label><div>@Subtext</div> ]]>
	/// with a BuildHash override, as in sbox-public #2206.
	/// </summary>
	class ClearableTextPanel : Panel
	{
		public string Text { get; set; }
		public string Subtext { get; set; }

		protected override string GetRenderTreeChecksum() => "ClearableTextPanel";
		protected override int BuildHash() => System.HashCode.Combine( Text, Subtext );

		protected override void BuildRenderTree( Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder __builder )
		{
			__builder.OpenElement( 0, "label" );
			__builder.AddContent( 1, Text );
			__builder.CloseElement();
			__builder.OpenElement( 2, "div" );
			__builder.AddContent( 3, Subtext );
			__builder.CloseElement();
		}
	}

	/// <summary>
	/// Mirrors generated razor for <![CDATA[ <label>@Text<span></span>@Trailing</label> ]]>
	/// </summary>
	class MixedLabelContentPanel : Panel
	{
		public string Text { get; set; }
		public string Trailing { get; set; }

		protected override string GetRenderTreeChecksum() => "MixedLabelContentPanel";
		protected override int BuildHash() => System.HashCode.Combine( Text, Trailing );

		protected override void BuildRenderTree( Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder __builder )
		{
			__builder.OpenElement( 0, "label" );
			__builder.AddContent( 1, Text );
			__builder.OpenElement( 2, "span" );
			__builder.CloseElement();
			__builder.AddContent( 3, Trailing );
			__builder.CloseElement();
		}
	}

	[TestMethod]
	public void RazorTextContentClearsWhenSetToEmptyString()
	{
		var panel = new ClearableTextPanel { Text = "Announcement", Subtext = "Details" };
		panel.TickInternal();

		var label = (Label)panel.Children.First();
		var generated = (Label)panel.Children.Last().Children.Single();
		Assert.AreEqual( "Announcement", label.Text );
		Assert.AreEqual( "Details", generated.Text );

		panel.Text = string.Empty;
		panel.Subtext = "";
		panel.TickInternal();
		GlobalContext.Current.UISystem.RunDeferredDeletion();

		Assert.AreSame( label, panel.Children.First() );
		Assert.AreEqual( string.Empty, label.Text );
		Assert.AreSame( generated, panel.Children.Last().Children.Single() );
		Assert.IsTrue( generated.IsValid );
		Assert.AreEqual( string.Empty, generated.Text );

		panel.Delete( true );
	}

	[TestMethod]
	public void RazorLabelTrailingEmptyContentKeepsEarlierText()
	{
		var panel = new MixedLabelContentPanel { Text = "Hello", Trailing = string.Empty };
		panel.TickInternal();

		// Labels can't hold children, so the span is re-parented as a sibling of the label
		var label = panel.Children.OfType<Label>().Single();
		Assert.AreEqual( "Hello", label.Text );

		// A trailing empty binding after a child element must not erase the leading text
		panel.Text = "World";
		panel.TickInternal();
		Assert.AreEqual( "World", label.Text );

		// Clearing the leading binding still clears the label
		panel.Text = string.Empty;
		panel.TickInternal();
		Assert.AreSame( label, panel.Children.OfType<Label>().Single() );
		Assert.AreEqual( string.Empty, label.Text );

		panel.Delete( true );
	}

	/// <summary>
	/// Mirrors generated razor for <![CDATA[ <label><span></span>@Text</label> ]]>
	/// </summary>
	class ChildFirstLabelPanel : Panel
	{
		public string Text { get; set; }

		protected override string GetRenderTreeChecksum() => "ChildFirstLabelPanel";
		protected override int BuildHash() => System.HashCode.Combine( Text );

		protected override void BuildRenderTree( Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder __builder )
		{
			__builder.OpenElement( 0, "label" );
			__builder.OpenElement( 1, "span" );
			__builder.CloseElement();
			__builder.AddContent( 2, Text );
			__builder.CloseElement();
		}
	}

	[TestMethod]
	public void RazorLabelContentAfterChildElementClearsWhenSetToEmptyString()
	{
		var panel = new ChildFirstLabelPanel { Text = "Announcement" };
		panel.TickInternal();

		var label = panel.Children.OfType<Label>().Single();
		Assert.AreEqual( "Announcement", label.Text );

		// The only text binding follows a child element - clearing it must still clear the same label
		panel.Text = string.Empty;
		panel.TickInternal();

		Assert.AreSame( label, panel.Children.OfType<Label>().Single() );
		Assert.AreEqual( string.Empty, label.Text );

		panel.Delete( true );
	}
}
