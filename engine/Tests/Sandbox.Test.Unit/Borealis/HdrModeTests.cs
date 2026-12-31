using Sandbox.Engine;

namespace Rendering;

/// <summary>What the game window presents in HDR from the player's settings and the display (<see cref="GameWindow.HdrMode"/>).</summary>
[TestClass]
public class HdrModeTests
{
	static readonly HdrDisplay Display = new( 200, 5 );

	[TestMethod]
	public void OffOrOnAnSdrDisplayIsNull()
	{
		Assert.IsNull( new GameWindow.HdrMode( false, 0, 0 ).For( Display ) );
		Assert.IsNull( new GameWindow.HdrMode( true, 0, 0 ).For( null ) );
	}

	[TestMethod]
	public void ZeroFollowsTheDisplay()
	{
		Assert.AreEqual( new HdrOutput( 200, 5 ), new GameWindow.HdrMode( true, 0, 0 ).For( Display ) );
	}

	[TestMethod]
	public void SettingsReplaceTheDisplays()
	{
		// The display's 1000 nits over a brighter white
		Assert.AreEqual( new HdrOutput( 250, 4 ), new GameWindow.HdrMode( true, 250, 0 ).For( Display ) );
		Assert.AreEqual( new HdrOutput( 200, 3 ), new GameWindow.HdrMode( true, 0, 600 ).For( Display ) );

		// Never dimmer than white
		Assert.AreEqual( new HdrOutput( 500, 1 ), new GameWindow.HdrMode( true, 500, 400 ).For( Display ) );
	}
}
