using System;
using System.Threading.Tasks;
using Sandbox.Rendering.Bridge;

namespace TextureTests;

// A camera render writes its pixels into a game bitmap that another thread may dispose
[TestClass]
public class BitmapRenderWriteTests
{
	[TestMethod]
	public void WriteWaitsForTheBitmapLock()
	{
		using var bitmap = new Bitmap( 16, 16 );
		var pixels = new byte[16 * 16 * 4];
		pixels.AsSpan().Fill( 0xFF );

		Task writing;
		lock ( bitmap.Sync )
		{
			writing = Task.Run( () => SceneBridge.Write( bitmap, pixels ) );
			Assert.IsFalse( writing.Wait( 100 ), "The render wrote into the bitmap while another thread held it" );
		}

		Assert.IsTrue( writing.Wait( 10000 ) );
		Assert.AreEqual( new Color32( 255, 255, 255, 255 ), bitmap.GetPixel( 3, 3 ).ToColor32() );
	}

	[TestMethod]
	public void WriteIntoADisposedBitmapDoesNothing()
	{
		var bitmap = new Bitmap( 16, 16 );
		bitmap.Dispose();

		SceneBridge.Write( bitmap, new byte[16 * 16 * 4] );

		Assert.IsFalse( bitmap.IsValid );
	}
}
