using System.Collections.Generic;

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
	/// Whether the addon is enabled, defaulting to off for addons from other games.
	/// </summary>
	public static bool IsAddonEnabled( string gameIdent, Sandbox.Storage.QueryItem item )
		=> WorkshopAddons.IsAddonEnabled( gameIdent, item.Id, WorkshopAddons.TargetsGame( item, gameIdent ) );

	/// <summary>
	/// Whether the Workshop tags and addon metadata agree on a target accepted by this game.
	/// </summary>
	public static bool IsAddonForGame( Sandbox.Storage.QueryItem item, string gameIdent, string[] compatibleTargets )
		=> WorkshopAddons.IsAddonForGame( item, gameIdent, compatibleTargets, requireTargetTag: true );

	/// <summary>
	/// Enable or disable an addon for this game without unsubscribing from it.
	/// </summary>
	public static void SetAddonEnabled( string gameIdent, ulong id, bool enabled ) => WorkshopAddons.SetAddonEnabled( gameIdent, id, enabled );

	/// <summary>
	/// Enable or disable many addons for this game at once.
	/// </summary>
	public static void SetAddonsEnabled( string gameIdent, IEnumerable<ulong> ids, bool enabled ) => WorkshopAddons.SetAddonsEnabled( gameIdent, ids, enabled );
}
