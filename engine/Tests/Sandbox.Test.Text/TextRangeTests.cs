using Microsoft.VisualStudio.TestTools.UnitTesting;
using Topten.RichTextKit;

namespace TextTests;

/// <summary>
/// Text ranges follow the text they cover through an edit, keeping which end is the caret.
/// </summary>
[TestClass]
public class TextRangeTests
{
	[TestMethod]
	public void ReversedRangeStaysReversedWithInsertInside()
	{
		var range = new TextRange( 10, 2 ).UpdateForEdit( 5, 0, 3 );

		Assert.AreEqual( 13, range.Start );
		Assert.AreEqual( 2, range.End );
	}
}
