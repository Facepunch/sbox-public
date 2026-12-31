using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox.UI;

namespace DesktopTests;

[TestClass]
public class SurfaceWindowPresentationTests
{
	[TestMethod]
	[DataRow( true, "wayland", true )]
	[DataRow( true, "WAYLAND", true )]
	[DataRow( true, "x11", false )]
	[DataRow( true, "", false )]
	[DataRow( true, null, false )]
	[DataRow( false, "wayland", false )]
	public void WaylandShowPolicyMatchesLinuxWaylandDriverOnly( bool isLinux, string driver, bool expected )
	{
		Assert.AreEqual( expected, SurfaceWindow.ShouldShowBeforePresent( isLinux, driver ) );
	}

	[TestMethod]
	public void FirstShowTimingRespectsWaylandAndSizeToContents()
	{
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.BeforeLayout, SurfaceWindow.GetFirstShowTiming( isShown: false, sizeToContents: false, showBeforePresent: true ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.BeforePresent, SurfaceWindow.GetFirstShowTiming( isShown: false, sizeToContents: true, showBeforePresent: true ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.AfterPresent, SurfaceWindow.GetFirstShowTiming( isShown: false, sizeToContents: false, showBeforePresent: false ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.AfterPresent, SurfaceWindow.GetFirstShowTiming( isShown: false, sizeToContents: true, showBeforePresent: false ) );

		Assert.AreEqual( SurfaceWindow.FirstShowTiming.None, SurfaceWindow.GetFirstShowTiming( isShown: true, sizeToContents: false, showBeforePresent: true ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.None, SurfaceWindow.GetFirstShowTiming( isShown: true, sizeToContents: true, showBeforePresent: true ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.None, SurfaceWindow.GetFirstShowTiming( isShown: true, sizeToContents: false, showBeforePresent: false ) );
		Assert.AreEqual( SurfaceWindow.FirstShowTiming.None, SurfaceWindow.GetFirstShowTiming( isShown: true, sizeToContents: true, showBeforePresent: false ) );
	}

	[TestMethod]
	[DataRow( true, false, false, true )]
	[DataRow( true, false, true, true )]
	[DataRow( true, true, false, true )]
	[DataRow( true, true, true, true )]
	[DataRow( false, false, false, false )]
	[DataRow( false, false, true, false )]
	[DataRow( false, true, false, true )]
	[DataRow( false, true, true, false )]
	public void FrameSkipsWhenMinimizedOrHiddenAfterFirstShow( bool isMinimized, bool isShown, bool isVisible, bool expected )
	{
		Assert.AreEqual( expected, SurfaceWindow.ShouldSkipFrame( isMinimized, isShown, isVisible ) );
	}
}
