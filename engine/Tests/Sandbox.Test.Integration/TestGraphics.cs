/// <summary>
/// Tests that draw run with <c>SBOX_TEST_GRAPHICS=1</c>, which draws on Borealis.Vulkan as the game and the editor do
/// (<c>TestAppSystem</c>); headless runs (the default) skip them.
/// </summary>
internal static class TestGraphics
{
	public static void Require()
	{
		if ( !Graphics.IsAvailable ) Missing.Gpu( "Set SBOX_TEST_GRAPHICS=1 to draw on Borealis.Vulkan." );

		// A test process has no engine loop, so nothing else moves the device on to its next frame: each test starts one,
		// and what earlier tests drew with and let go is recycled as the game's frames recycle it. Without it the whole run
		// piles up on one frame (130 MB a bitmap render), which a driver that can't page video memory out runs out of.
		Application.FrameCount++;
	}
}
