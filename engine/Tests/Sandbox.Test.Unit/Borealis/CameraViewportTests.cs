using Sandbox.Rendering.Bridge;

namespace BorealisTests;

/// <summary>
/// A camera drawing into part of the window (split screen, a picture in picture) renders its frame at that part's size, so
/// the output copy fills the part with the whole frame; a camera filling the window renders at the window's size.
/// </summary>
[TestClass]
public class CameraViewportTests
{
	[TestMethod]
	public void AWholeWindowIsNotAPart()
	{
		Assert.IsFalse( SceneBridge.PartOfWindow( new Rect( 0, 0, 1600, 900 ), new Vector2( 1600, 900 ) ) );
	}

	[TestMethod]
	[DataRow( 0f, 0f, 400f, 450f )]
	[DataRow( 400f, 0f, 400f, 450f )]
	[DataRow( 0f, 450f, 1600f, 450f )]
	[DataRow( 800f, 0f, 800f, 900f )]
	[DataRow( 10f, 10f, 1600f, 900f )]
	public void ATileIsAPart( float x, float y, float width, float height )
	{
		Assert.IsTrue( SceneBridge.PartOfWindow( new Rect( x, y, width, height ), new Vector2( 1600, 900 ) ) );
	}
}
