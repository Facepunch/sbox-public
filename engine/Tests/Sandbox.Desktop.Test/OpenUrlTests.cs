using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox;
using System.Collections.Generic;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace DesktopTests;

[TestClass]
public class OpenUrlTests
{
	[TestMethod]
	[DataRow( "https://example.com/path?q=1", "https://example.com/path?q=1" )]
	[DataRow( "HTTP://EXAMPLE.COM/a b", "http://example.com/a%20b" )]
	[DataRow( "https://b\u00fccher.example/", "https://xn--bcher-kva.example/" )]
	public void OpensNormalizedWebLinks( string url, string expected )
	{
		var opened = new List<string>();
		DesktopApplication.OpenUrl( url, opened.Add );
		CollectionAssert.AreEqual( new[] { expected }, opened );
	}

	[TestMethod]
	[DataRow( null )]
	[DataRow( "" )]
	[DataRow( "   " )]
	[DataRow( "file:///C:/example/document.txt" )]
	[DataRow( "custom://example/resource" )]
	[DataRow( "C:\\example\\document.txt" )]
	[DataRow( "\\\\example\\share\\document.txt" )]
	[DataRow( "/tmp/example.txt" )]
	[DataRow( "example.com/path" )]
	[DataRow( "https://user@example.com/" )]
	[DataRow( "https://user:password@example.com/" )]
	[DataRow( "ftp://example.com/file" )]
	[DataRow( "mailto:someone@example.com" )]
	[DataRow( "https://\u200D.com/" )]
	public void RejectsNonWebOrInvalidLinksWithoutOpeningAnything( string url )
	{
		DesktopApplication.OpenUrl( url, _ => Assert.Fail( "Rejected links must not reach the desktop opener." ) );
	}

	[TestMethod]
	public void RejectsVeryLongLinksWithoutOpeningAnything()
	{
		DesktopApplication.OpenUrl( "https://example.com/" + new string( 'a', 2048 ),
			_ => Assert.Fail( "Oversized links must not reach the desktop opener." ) );
	}
}
