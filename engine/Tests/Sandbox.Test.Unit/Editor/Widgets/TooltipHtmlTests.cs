using Editor;

namespace EditorTests.Widgets;

[TestClass]
public class TooltipHtmlTests
{
	[TestMethod]
	[DataRow( "<b>One</b>\r\ntwo\r\n", "<b>One</b> two", DisplayName = "Line endings are only space" )]
	[DataRow( "One\r\n<br />\r\ntwo", "One<br>two", DisplayName = "No space around a break" )]
	[DataRow( "One<br/> <br/>two", "One<br><br>two", DisplayName = "Breaks aren't merged" )]
	[DataRow( "<h3>Title</h3><p>Text</p>", "<b>Title</b><br>Text", DisplayName = "Headings are bold and on their own line" )]
	[DataRow( "<p>One</p>\r\n<p>Two</p>", "One<br>Two", DisplayName = "Paragraphs" )]
	[DataRow( "One\r\n<hr />\r\n<b>Two</b>", "One<br><br><b>Two</b>", DisplayName = "A rule is an empty line" )]
	[DataRow( "<pre>One</pre>", "<pre>One</pre>", DisplayName = "Tags that start the same are left alone" )]
	public void Flatten( string html, string expected ) => Assert.AreEqual( expected, TooltipHtml.Flatten( html ) );

	[TestMethod]
	public void FlattenGameObject()
	{
		var html = "<h3>2D Skybox</h3>\r\n<br />\r\n<i>skybox</i>\r\n<hr />\r\n<b>Components:</b>\r\n<br />\r\n- 2D Skybox\r\n<br />\r\n- Envmap Probe\r\n";

		Assert.AreEqual( "<b>2D Skybox</b><br><br><em>skybox</em><br><br><b>Components:</b><br>- 2D Skybox<br>- Envmap Probe", TooltipHtml.Flatten( html ) );
	}

	[TestMethod]
	public void IsHtml()
	{
		Assert.IsTrue( TooltipHtml.IsHtml( "Some <b>bold</b>" ) );
		Assert.IsFalse( TooltipHtml.IsHtml( "1 < 2 and 3 > 2" ) );
	}
}
