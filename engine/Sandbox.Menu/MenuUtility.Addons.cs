namespace Sandbox;

/// <summary>
/// Workshop addon browsing and per-game preferences for the menu.
/// </summary>
public static partial class MenuUtility
{
	/// <summary>
	/// Whether this addon is enabled for the next time the user hosts this game.
	/// </summary>
	public static bool IsAddonEnabled( string gameIdent, ulong id ) => WorkshopAddons.IsAddonEnabled( gameIdent, id );

	/// <summary>
	/// Enable or disable an addon for this game without unsubscribing from it.
	/// </summary>
	public static void SetAddonEnabled( string gameIdent, ulong id, bool enabled ) => WorkshopAddons.SetAddonEnabled( gameIdent, id, enabled );
}
