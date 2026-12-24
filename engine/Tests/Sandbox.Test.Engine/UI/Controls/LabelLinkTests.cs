using Sandbox.Html;
using Sandbox.Modals;
using Sandbox.UI;
using System.Reflection;

namespace UITests;

// Game code controls both the rich text and the clicks it gets, so a link must ask the user before it opens
[TestClass]
[DoNotParallelize] // Swaps IModalSystem.Current
public class LabelLinkTests
{
	[TestMethod]
	public void ClickedLinkAsksTheUser()
	{
		var previous = IModalSystem.Current;
		var modals = new RecordingModalSystem();
		IModalSystem.Current = modals;

		try
		{
			var label = new Label();
			var link = INode.Parse( "<a href=\"https://example.com/x\">x</a>" ).Children.First();
			typeof( Label ).GetField( "hoveredNode", BindingFlags.Instance | BindingFlags.NonPublic ).SetValue( label, link );

			typeof( Label ).GetMethod( "OnClick", BindingFlags.Instance | BindingFlags.NonPublic )
				.Invoke( label, [new MousePanelEvent( "onclick", label, "mouseleft" )] );

			CollectionAssert.AreEqual( new[] { "https://example.com/x" }, modals.OpenedUrls );
		}
		finally
		{
			IModalSystem.Current = previous;
		}
	}
}
