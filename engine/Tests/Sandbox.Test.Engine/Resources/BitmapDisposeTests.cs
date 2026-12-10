using System;
using System.Threading;
using System.Threading.Tasks;

namespace ResourceTests;

// Dispose frees the pixels and Skia objects that an operation on another thread may still be using
[TestClass]
public class BitmapDisposeTests
{
	[TestMethod]
	public void DisposeWaitsForAnOperationInProgress()
	{
		using var bitmap = new Bitmap( 64, 64 );
		using var inOperation = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();

		var operation = Task.Run( () =>
		{
			lock ( bitmap.Sync )
			{
				inOperation.Set();
				release.Wait( 10000 );
				bitmap.SetPixels( new Color[64 * 64] );
			}
		} );

		Assert.IsTrue( inOperation.Wait( 10000 ), "The operation never started" );

		var dispose = Task.Run( bitmap.Dispose );
		Assert.IsFalse( dispose.Wait( 250 ), "Dispose freed the bitmap while another thread was writing its pixels" );
		Assert.IsTrue( bitmap.IsValid );

		release.Set();
		operation.Wait( 10000 );
		Assert.IsTrue( dispose.Wait( 10000 ) );
		Assert.IsFalse( bitmap.IsValid );
	}

	[TestMethod]
	[DataRow( "DrawRect" )]
	[DataRow( "DrawBitmap" )]
	[DataRow( "Clear" )]
	[DataRow( "GetPixels" )]
	[DataRow( "SetPixels" )]
	[DataRow( "Blur" )]
	[DataRow( "Resize" )]
	[DataRow( "ToPng" )]
	public void OperationsWaitForTheLock( string name )
	{
		using var bitmap = new Bitmap( 16, 16 );
		using var other = new Bitmap( 16, 16 );

		Action operation = name switch
		{
			"DrawRect" => () => bitmap.DrawRect( new Rect( 0, 0, 4, 4 ) ),
			"DrawBitmap" => () => other.DrawBitmap( bitmap, other.Rect ),
			"Clear" => () => bitmap.Clear( Color.Red ),
			"GetPixels" => () => bitmap.GetPixels(),
			"SetPixels" => () => bitmap.SetPixels( new Color[16 * 16] ),
			"Blur" => () => bitmap.Blur( 2 ),
			"Resize" => () => bitmap.Resize( 8, 8 ).Dispose(),
			_ => () => bitmap.ToPng(),
		};

		Task running;
		lock ( bitmap.Sync )
		{
			running = Task.Run( operation );
			Assert.IsFalse( running.Wait( 100 ), $"{name} ran while another thread held the bitmap" );
		}

		Assert.IsTrue( running.Wait( 10000 ) );
	}

	// Two threads drawing a pair of bitmaps into each other must not take their locks in opposite orders
	[TestMethod]
	public void CrossDrawingDoesNotDeadlock()
	{
		using var a = new Bitmap( 8, 8 );
		using var b = new Bitmap( 8, 8 );

		var ab = Task.Run( () => { for ( var i = 0; i < 20000; i++ ) a.DrawBitmap( b, a.Rect ); } );
		var ba = Task.Run( () => { for ( var i = 0; i < 20000; i++ ) b.DrawBitmap( a, b.Rect ); } );

		Assert.IsTrue( Task.WaitAll( [ab, ba], 30000 ), "Drawing two bitmaps into each other deadlocked" );
	}
}
