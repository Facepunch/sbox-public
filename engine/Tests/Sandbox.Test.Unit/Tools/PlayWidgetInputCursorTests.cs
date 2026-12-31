using Editor;
using Sandbox.Engine;
using System.Collections.Generic;

namespace Test.Tools;

[TestClass, DoNotParallelize]
public class PlayWidgetInputCursorTests
{
	sealed class FakeHostInputSurface : IHostInputSurface
	{
		public readonly List<string> Cursors = new();
		public bool SetMouseCapture( bool capture ) => capture;
		public void WarpCursor( Vector2 position ) { }
		public void SetCursor( string name ) => Cursors.Add( name );
	}

	[TestMethod]
	[DataRow( "none", CursorShape.Blank )]
	[DataRow( "None", CursorShape.Blank )]
	[DataRow( "pointer", CursorShape.Finger )]
	[DataRow( " POINTER ", CursorShape.Finger )]
	[DataRow( "hand", CursorShape.Finger )]
	[DataRow( "text", CursorShape.IBeam )]
	[DataRow( "IBEAM", CursorShape.IBeam )]
	[DataRow( "crosshair", CursorShape.Cross )]
	[DataRow( "wait", CursorShape.Wait )]
	[DataRow( "hourglass", CursorShape.Wait )]
	[DataRow( "progress", CursorShape.Busy )]
	[DataRow( "move", CursorShape.SizeAll )]
	[DataRow( "all-scroll", CursorShape.SizeAll )]
	[DataRow( "grab", CursorShape.OpenHand )]
	[DataRow( "grabbing", CursorShape.ClosedHand )]
	[DataRow( "not-allowed", CursorShape.Forbidden )]
	[DataRow( "no-drop", CursorShape.Forbidden )]
	[DataRow( "row-resize", CursorShape.SizeV )]
	[DataRow( "ns-resize", CursorShape.SizeV )]
	[DataRow( "sizens", CursorShape.SizeV )]
	[DataRow( "n-resize", CursorShape.SizeV )]
	[DataRow( "s-resize", CursorShape.SizeV )]
	[DataRow( "col-resize", CursorShape.SizeH )]
	[DataRow( "ew-resize", CursorShape.SizeH )]
	[DataRow( "sizewe", CursorShape.SizeH )]
	[DataRow( "e-resize", CursorShape.SizeH )]
	[DataRow( "w-resize", CursorShape.SizeH )]
	[DataRow( "nwse-resize", CursorShape.SizeFDiag )]
	[DataRow( "sizenwse", CursorShape.SizeFDiag )]
	[DataRow( "nw-resize", CursorShape.SizeFDiag )]
	[DataRow( "se-resize", CursorShape.SizeFDiag )]
	[DataRow( "nesw-resize", CursorShape.SizeBDiag )]
	[DataRow( "sizenesw", CursorShape.SizeBDiag )]
	[DataRow( "ne-resize", CursorShape.SizeBDiag )]
	[DataRow( "sw-resize", CursorShape.SizeBDiag )]
	[DataRow( "arrow", CursorShape.Arrow )]
	[DataRow( "default", CursorShape.Arrow )]
	[DataRow( "", CursorShape.Arrow )]
	[DataRow( null, CursorShape.Arrow )]
	[DataRow( "unknown-cursor", CursorShape.Arrow )]
	public void CursorForMapsCssAndEngineNamesWithoutReturningNone( string name, CursorShape expected )
	{
		var actual = PlayWidgetInput.CursorFor( name );
		Assert.AreEqual( expected, actual );
		Assert.AreNotEqual( CursorShape.None, actual );
	}

	[TestMethod]
	public void UnfocusedHostSurfaceDoesNotForwardCursorChangesImmediately()
	{
		var surface = new FakeHostInputSurface();
		WindowInput.SetHostSurface( surface );
		try
		{
			WindowInput.SetCursor( "pointer" );
			Assert.AreEqual( 0, surface.Cursors.Count );
		}
		finally
		{
			WindowInput.SetHostSurface( null );
		}
	}
}
