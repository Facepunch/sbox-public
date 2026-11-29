namespace EngineTests;

/// <summary>
/// A callback transfers its UTF-8 result to one caller, independently of later callbacks.
/// </summary>
[TestClass]
public class InteropCallbackStringTests
{
	/// <summary>
	/// Returning a second result on the same thread leaves the first allocation readable.
	/// </summary>
	[TestMethod]
	public void CallbackResultsCanBeConsumedInReverseOrder()
	{
		var first = InteropData.FromCallbackString( "café" );
		var second = InteropData.FromCallbackString( "second" );

		var later = second.TakeString();
		var earlier = first.TakeString();

		Assert.AreEqual( "second", later );
		Assert.AreEqual( "café", earlier );
	}

	/// <summary>
	/// The callback wire result preserves a null result and a present, empty string.
	/// </summary>
	[TestMethod]
	public void NullAndEmptyCallbackStringsAreDistinct()
	{
		Assert.IsNull( InteropData.FromCallbackString( null ).TakeString() );
		Assert.AreEqual( "", InteropData.FromCallbackString( "" ).TakeString() );
	}
}
