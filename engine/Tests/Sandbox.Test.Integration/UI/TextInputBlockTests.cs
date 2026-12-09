using Sandbox.Engine;
using Sandbox.UI;
using NativeEngine;

namespace UITests;

/// <summary>
/// Keys held when the UI takes the keyboard don't type, but keys pressed after that do.
/// </summary>
[TestClass]
[DoNotParallelize]
public class TextInputBlockTests
{
	sealed class Recorder : Panel
	{
		public string Typed = "";
		public override void OnKeyTyped( char k, KeyboardModifiers modifiers ) => Typed += k;
	}

	/// <summary>
	/// Types <paramref name="text"/> with <paramref name="opener"/> held from before the UI took focus.
	/// </summary>
	static string TypeWhileHolding( ButtonCode opener, ButtonCode next, string text )
	{
		using var surface = new UISurface();
		var panel = new Recorder { Parent = surface.Root };
		var context = new InputContext { TargetUISystem = surface.System };

		context.IN_Button( true, opener, opener, false, default );
		context.UpdateInputFromUI( InputContext.InputState.UI, panel, false, InputContext.InputState.UI, panel );

		context.IN_Text( "y" );
		context.IN_Button( true, next, next, false, default );
		context.IN_Text( text );

		surface.System.InputEventQueue.TickFocused( panel );
		return panel.Typed;
	}

	[TestMethod]
	public void NewKeyTypesWhileOpenerIsHeld()
	{
		Assert.AreEqual( "/", TypeWhileHolding( ButtonCode.KEY_Y, ButtonCode.KEY_SLASH, "/" ) );
	}

	[TestMethod]
	public void ModifierKeepsHeldKeyBlocked()
	{
		Assert.AreEqual( "", TypeWhileHolding( ButtonCode.KEY_Y, ButtonCode.KEY_LSHIFT, "Y" ) );
	}
}
