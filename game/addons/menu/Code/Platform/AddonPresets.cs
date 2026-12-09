using Sandbox;

namespace MenuProject.Platform;

/// <summary>
/// A game's addon presets - named sets of the subscribed addons that are on (<see cref="AddonsPage"/>). Kept in
/// the menu's cookies, a list for each game.
/// </summary>
public static class AddonPresets
{
	static string CookieOf( string game ) => $"platform.addonpresets.{game.ToLowerInvariant()}";

	/// <summary>
	/// The game's presets by name, in name order - each the addons it has on
	/// </summary>
	public static SortedDictionary<string, ulong[]> For( string game )
	{
		var presets = new SortedDictionary<string, ulong[]>( StringComparer.OrdinalIgnoreCase );
		if ( string.IsNullOrEmpty( game ) ) return presets;

		var saved = Game.Cookies.Get<Dictionary<string, ulong[]>>( CookieOf( game ), null );
		if ( saved is null ) return presets;

		foreach ( var (name, addons) in saved )
		{
			presets[name] = addons ?? [];
		}

		return presets;
	}

	/// <summary>
	/// Keep these addons under this name, in place of one already called that
	/// </summary>
	public static void Save( string game, string name, IEnumerable<ulong> addons )
	{
		var presets = For( game );
		presets[name] = addons.Distinct().ToArray();
		Game.Cookies.Set( CookieOf( game ), presets );
	}

	/// <summary>
	/// Forget a preset - what's subscribed to and what's on stay as they are
	/// </summary>
	public static void Delete( string game, string name )
	{
		var presets = For( game );
		if ( !presets.Remove( name ) ) return;

		if ( presets.Count == 0 ) Game.Cookies.Remove( CookieOf( game ) );
		else Game.Cookies.Set( CookieOf( game ), presets );
	}
}
