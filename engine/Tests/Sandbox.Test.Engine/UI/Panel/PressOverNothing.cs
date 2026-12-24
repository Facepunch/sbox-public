using Sandbox.UI;
using static UITests.UiTesting;

namespace UITests.Panels;

/// <summary>
/// A press where there's no panel at all still registers - that press is what closes an open
/// popup when you click on nothing.
/// </summary>
[TestClass]
[DoNotParallelize] // Modifies UI System Global
public class PressOverNothingTest
{
	[TestMethod]
	public void PressingOverNothingStillCountsAsAPress()
	{
		using var surface = new UISurface { Size = new Vector2( 800, 600 ), MouseInside = true };
		surface.Root.Style.PointerEvents = PointerEvents.None;
		Frame( surface );

		surface.MousePosition = new Vector2( 700, 500 );
		HoldLeftButton( surface, true );
		Frame( surface );

		Assert.IsNull( surface.Hovered );
		Assert.IsTrue( surface.Input.MouseStates[0].Pressed );

		HoldLeftButton( surface, false );
		Frame( surface );

		Assert.IsFalse( surface.Input.MouseStates[0].Pressed );
	}

	[TestMethod]
	public void PressingOverNothingClearsFocus()
	{
		using var surface = new UISurface { Size = new Vector2( 800, 600 ), MouseInside = true };
		surface.Root.Style.PointerEvents = PointerEvents.None;
		var panel = new Panel { Parent = surface.Root, AcceptsFocus = true };
		panel.Style.Width = 100;
		panel.Style.Height = 100;
		Frame( surface );

		panel.Focus();
		Frame( surface );
		Assert.AreSame( panel, surface.Focus );

		surface.MousePosition = new Vector2( 700, 500 );
		Frame( surface );
		Assert.AreSame( panel, surface.Focus, "Moving off it isn't clicking away" );

		HoldLeftButton( surface, true );
		Frame( surface );

		Assert.IsNull( surface.Hovered );
		Assert.IsNull( surface.Focus );
	}

	/// <summary>
	/// Sets the raw button state the input tick reads. SetMouseButton would do it, but it also
	/// queues a button event that asks the native input system for a virtual key, and there's
	/// no native input system here.
	/// </summary>
	static void HoldLeftButton( UISurface surface, bool down )
	{
		surface.Input.AddMouseButton( NativeEngine.ButtonCode.MouseLeft, down, default );
	}
}
