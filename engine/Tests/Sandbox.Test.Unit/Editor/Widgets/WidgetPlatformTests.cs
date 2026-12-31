using Editor;
using System;
using System.IO;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class WidgetPlatformTests : WidgetTest
{
	[TestMethod]
	public void CursorPictures()
	{
		var pixels = Cursors.ToPixels( " #\n.", out var width, out var height );
		Assert.AreEqual( (2, 2), (width, height) );
		CollectionAssert.AreEqual( new byte[] { 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 255, 0, 0, 0, 0 }, pixels );

		foreach ( var picture in new[] { Cursors.OpenHand, Cursors.ClosedHand, Cursors.DragCopy, Cursors.DragLink } )
		{
			Cursors.ToPixels( picture, out width, out height );
			Assert.IsTrue( width is > 0 and <= 32 && height is > 0 and <= 32, $"{width}x{height}" );
		}
	}

	[TestMethod]
	public void PlainTooltipsKeepTheirLines()
	{
		var widget = Window( 100, 100 );
		Sandbox.UI.WhiteSpace? Lines( string text )
		{
			widget.ToolTip = text;
			var panel = new WidgetPanel( widget );
			var tooltip = panel.BuildTooltip();
			var lines = tooltip.Style.WhiteSpace;
			tooltip.Delete( true );
			panel.Delete( true );
			return lines;
		}

		Assert.AreEqual( Sandbox.UI.WhiteSpace.PreWrap, Lines( "One\nTwo" ) );
		Assert.AreEqual( null, Lines( "<b>One</b><br>\nTwo" ), "HTML has its own." );
	}

	sealed class TipList : ListView
	{
		protected override string GetTooltip( object item ) => item as string;
	}

	[TestMethod]
	public void EachItemInAListHasItsOwnTooltip()
	{
		var list = Window( new TipList { Size = 100 } );
		using var surface = new Sandbox.UI.UISurface();
		list.AttachPanel( surface.Root );
		surface.Tooltips.Delay = 0;

		string Hover( string item )
		{
			list.InternalHoverChange( item is null ? null : new VirtualWidget { Object = item } );
			surface.Tooltips.SetHovered( list.DrawnBy );
			surface.Tooltips.Frame( default, true );
			return surface.Tooltips.Current?.Children.OfType<Sandbox.UI.Label>().Single().Text;
		}

		Assert.AreEqual( "One", Hover( "One" ) );
		Assert.AreEqual( "Two", Hover( "Two" ) );
		Assert.IsNull( Hover( null ) );
	}

	[TestMethod]
	public void MacMessagesAreQuoted()
	{
		Assert.AreEqual( "\"say \\\"hi\\\" \\\\ bye now\"", DesktopNotification.AppleScript( "say \"hi\" \\ bye\nnow" ) );
	}

	[TestMethod]
	public void CursorComesWithItsImage()
	{
		var window = Window();
		var child = new TestWidget( "child", window );
		var image = new Pixmap( 16, 16 );
		window.PixmapCursor = image;

		Assert.AreEqual( CursorShape.CustomCursor, child.GetEffectiveCursor( out var found ) );
		Assert.AreSame( image, found );

		child.Cursor = CursorShape.Finger;
		Assert.AreEqual( CursorShape.Finger, child.GetEffectiveCursor( out found ) );
		Assert.IsNull( found );
	}

	[TestMethod]
	public void FileIconsAreTheSystems()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Icons come from Explorer" );

		var icon = WindowsDesktop.GetFileIcon( Environment.ProcessPath, 48, 48 );
		Assert.IsNotNull( icon );
		Assert.AreEqual( new Vector2( 48, 48 ), icon.Size );
		Assert.IsTrue( icon.HasAlpha );

		Assert.IsNull( WindowsDesktop.GetFileIcon( Path.Combine( Path.GetTempPath(), "nothing here.txt" ), 48, 48 ) );
	}
}
