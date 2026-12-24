using Editor.ShaderGraph;
using Sandbox.UI;
using System.Collections.Generic;

namespace EditorTests;

[TestClass]
public class ShaderGraphShortcutsTests
{
	sealed class ShortcutHost : Panel
	{
		public List<string> Triggered { get; } = [];
		public List<string> BubbledToRoot { get; } = [];

		public override void OnButtonTyped( ButtonEvent e )
		{
			if ( ShaderGraphShortcuts.IsTextInputActive( this, e ) )
			{
				if ( ShaderGraphShortcuts.AllowDuringTextInput( e ) )
				{
					Triggered.Add( e.HasShift ? "save_as" : "save" );
					e.StopPropagation = true;
					return;
				}

				BubbledToRoot.Add( e.Button );
				base.OnButtonTyped( e );
				return;
			}

			Triggered.Add( $"{e.KeyboardModifiers}:{e.Button}" );
			e.StopPropagation = true;
		}
	}

	sealed class CustomImePanel : Panel
	{
		public CustomImePanel() => AcceptsFocus = true;
		public override bool AcceptsImeInput => true;
	}

	static ButtonEvent Key( string button, KeyboardModifiers modifiers = KeyboardModifiers.None ) =>
		new( button, true, 0, modifiers );

	[TestMethod]
	public void TextEntryFocusBlocksCanvasAndEditingShortcutsButAllowsSave()
	{
		using var surface = new UISurface();
		var host = surface.Root.AddChild<ShortcutHost>();
		var entry = host.AddChild<TextEntry>();
		var number = host.AddChild<NumberEntry>();

		entry.Focus();
		surface.System.TickFocus();
		Assert.IsTrue( entry.HasFocus );

		// Bare keys, Shift+A/C, Alt+Up/Down, F2, Delete and Ctrl graph/editing keys must not trigger window shortcuts.
		foreach ( var e in new[]
		{
			Key( "1" ), Key( "4" ), Key( "9" ),
			Key( "f" ), Key( "m" ), Key( "delete" ), Key( "f2" ),
			Key( "a", KeyboardModifiers.Shift ), Key( "c", KeyboardModifiers.Shift ),
			Key( "up", KeyboardModifiers.Alt ), Key( "down", KeyboardModifiers.Alt ),
			Key( "a", KeyboardModifiers.Ctrl ), Key( "z", KeyboardModifiers.Ctrl ), Key( "y", KeyboardModifiers.Ctrl ),
			Key( "d", KeyboardModifiers.Ctrl ), Key( "g", KeyboardModifiers.Ctrl ), Key( "f", KeyboardModifiers.Ctrl ),
			Key( "s", KeyboardModifiers.Ctrl | KeyboardModifiers.Alt ),
		} )
		{
			entry.OnButtonTyped( e );
		}

		Assert.AreEqual( 0, host.Triggered.Count, $"Unexpected shortcuts while TextEntry focused: {string.Join( ", ", host.Triggered )}" );

		// Save (Ctrl+S / Ctrl+Shift+S) remains available while editing inspector text.
		entry.OnButtonTyped( Key( "s", KeyboardModifiers.Ctrl ) );
		entry.OnButtonTyped( Key( "s", KeyboardModifiers.Ctrl | KeyboardModifiers.Shift ) );
		CollectionAssert.AreEqual( new[] { "save", "save_as" }, host.Triggered );

		// NumberEntry (inherits TextEntry) also suppresses numeric quick-add shortcuts like '4'.
		host.Triggered.Clear();
		number.Focus();
		surface.System.TickFocus();
		Assert.IsTrue( number.HasFocus );
		number.OnButtonTyped( Key( "4" ) );
		number.OnButtonTyped( Key( "f" ) );
		Assert.AreEqual( 0, host.Triggered.Count );

		// Once focus leaves text inputs, shortcuts work normally again.
		number.Blur();
		surface.System.TickFocus();
		Assert.IsFalse( number.HasFocus );
		host.OnButtonTyped( Key( "4" ) );
		host.OnButtonTyped( Key( "f" ) );
		host.OnButtonTyped( Key( "m" ) );
		host.OnButtonTyped( Key( "delete" ) );
		CollectionAssert.AreEqual( new[] { "None:4", "None:f", "None:m", "None:delete" }, host.Triggered );
	}

	[TestMethod]
	public void PopupTextEntryBubblingThroughPopupSourceIsBlocked()
	{
		using var hostSurface = new UISurface();
		using var popupSurface = new UISurface();

		var host = hostSurface.Root.AddChild<ShortcutHost>();
		var anchor = host.AddChild<Button>();

		// Mirrors GraphSearch / ColorPickerControl popups living in a separate root and forwarding via PopupSource.
		var popup = popupSurface.Root.AddChild<Popup>();
		popup.PopupSource = anchor;
		var search = popup.AddChild<TextEntry>();
		search.Focus();
		popupSurface.System.TickFocus();
		Assert.IsTrue( search.HasFocus );

		search.OnButtonTyped( Key( "4" ) );
		search.OnButtonTyped( Key( "f" ) );
		search.OnButtonTyped( Key( "m" ) );
		search.OnButtonTyped( Key( "a", KeyboardModifiers.Shift ) );
		Assert.AreEqual( 0, host.Triggered.Count, $"Popup TextEntry leaked shortcuts: {string.Join( ", ", host.Triggered )}" );

		// Non-text button in the host window still fires shortcuts normally.
		anchor.Focus();
		hostSurface.System.TickFocus();
		anchor.OnButtonTyped( Key( "4" ) );
		CollectionAssert.AreEqual( new[] { "None:4" }, host.Triggered );
	}

	[TestMethod]
	public void CustomImeControlSuppressesShortcutsEvenWithoutStopPropagation()
	{
		using var surface = new UISurface();
		var host = surface.Root.AddChild<ShortcutHost>();
		var ime = host.AddChild<CustomImePanel>();

		ime.Focus();
		surface.System.TickFocus();
		Assert.IsTrue( ime.HasFocus );

		ime.OnButtonTyped( Key( "4" ) );
		ime.OnButtonTyped( Key( "delete" ) );
		Assert.AreEqual( 0, host.Triggered.Count );
		CollectionAssert.AreEqual( new[] { "4", "delete" }, host.BubbledToRoot );

		ime.Blur();
		surface.System.TickFocus();
		host.OnButtonTyped( Key( "4" ) );
		CollectionAssert.AreEqual( new[] { "None:4" }, host.Triggered );
	}
}
