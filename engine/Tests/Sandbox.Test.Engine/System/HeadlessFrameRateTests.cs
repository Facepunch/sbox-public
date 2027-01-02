using Sandbox.Engine;

namespace SystemTests;

/// <summary>
/// A headless server runs at 60 frames a second, and at sv_idle_fps while nobody is connected or joining.
/// </summary>
[TestClass]
public class HeadlessFrameRateTests
{
	[TestMethod]
	public void IdleServerUsesTheSetting()
	{
		var limit = EngineLoop.HeadlessFrameRateLimit( 0, 10 );
		Assert.AreEqual( 10, limit.FramesPerSecond );
		Assert.AreEqual( "sv_idle_fps", limit.Source );
	}

	[TestMethod]
	public void AnyConnectionKeeps60()
	{
		Assert.AreEqual( 60, EngineLoop.HeadlessFrameRateLimit( 1, 10 ).FramesPerSecond );
	}

	[TestMethod]
	public void NoNetworkYetKeeps60()
	{
		Assert.AreEqual( 60, EngineLoop.HeadlessFrameRateLimit( null, 10 ).FramesPerSecond );
	}

	[TestMethod]
	public void ZeroOrAbove60ChangesNothing()
	{
		Assert.AreEqual( 60, EngineLoop.HeadlessFrameRateLimit( 0, 0 ).FramesPerSecond );
		Assert.AreEqual( 60, EngineLoop.HeadlessFrameRateLimit( 0, 120 ).FramesPerSecond );
	}
}
