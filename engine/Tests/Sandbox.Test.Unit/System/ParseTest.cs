namespace SystemTests;

[TestClass]
public class ParseTest
{
	[TestMethod]
	public void ReadUntilOrEndLeavesFirstDelimiterAtCursor()
	{
		var p = new Parse( "x;body}tail" ) { Pointer = 2 };
		Assert.AreEqual( "body", p.ReadUntilOrEnd( ";{}" ) );
		Assert.AreEqual( '}', p.Current );
		Assert.AreEqual( string.Empty, p.ReadUntilOrEnd( "}" ) );
		Assert.AreEqual( "}tail", p.ReadUntilOrEnd( null ) );
		Assert.IsTrue( p.IsEnd );
		Assert.AreEqual( string.Empty, p.ReadUntilOrEnd( ";", acceptNone: true ) );
	}

	[TestMethod]
	public void ReadUntilOrEndRespectParens()
	{
		var p = new Parse( "cubic-bezier(0.1, 0.2, 0.3, 0.4), opacity" );
		Assert.AreEqual( "cubic-bezier(0.1, 0.2, 0.3, 0.4)", p.ReadUntilOrEnd( ",", true, false ) );

		p = new Parse( "outer(inner(a, b), c), next" );
		Assert.AreEqual( "outer(inner(a, b), c)", p.ReadUntilOrEnd( ",", true, false ) );

		p = new Parse( "[a, b, c], next" );
		Assert.AreEqual( "[a, b, c]", p.ReadUntilOrEnd( ",", true, false ) );

		p = new Parse( "{a, b, c}, next" );
		Assert.AreEqual( "{a, b, c}", p.ReadUntilOrEnd( ",", true, false ) );

		p = new Parse( ",rest" );
		Assert.AreEqual( string.Empty, p.ReadUntilOrEnd( ",", true, true ) );

		p = new Parse( "no commas here at all" );
		Assert.AreEqual( "no commas here at all", p.ReadUntilOrEnd( ",", true, false ) );

		p = new Parse( "cubic-bezier(0.1, 0.2)" );
		Assert.AreEqual( "cubic-bezier(0.1", p.ReadUntilOrEnd( ",", false ) );
	}

	[TestMethod]
	public void ReadWordRespectParens()
	{
		var p = new Parse( "cubic-bezier( 0.1, 0.2, 0.3, 0.4 ) trailing" );
		Assert.AreEqual( "cubic-bezier( 0.1, 0.2, 0.3, 0.4 )", p.ReadWord( null, true, true ) );

		p = new Parse( "steps(4, end) ease" );
		Assert.AreEqual( "steps(4, end)", p.ReadWord( null, true, true ) );

		p = new Parse( "ease-out next" );
		Assert.AreEqual( "ease-out", p.ReadWord( null, true, true ) );

		p = new Parse( "ease-out next" );
		Assert.AreEqual( "ease-out", p.ReadWord() );
	}

	[TestMethod]
	public void IsAndTrySkipUseOffset()
	{
		var p = new Parse( "a,b" );
		Assert.IsTrue( p.Is( ",b", 1 ) );
		Assert.IsFalse( p.Is( "a,", 1 ) );

		Assert.IsFalse( p.TrySkip( "a,", 1 ) );
		Assert.IsTrue( p.TrySkip( ",b", 1 ) );
		Assert.IsTrue( p.IsEnd );
	}
}
