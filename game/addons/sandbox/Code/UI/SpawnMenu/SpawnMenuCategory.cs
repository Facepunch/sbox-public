public static class SpawnMenuCategory
{
	public static string Root( string category )
	{
		var normalized = Normalize( category );
		if ( string.IsNullOrEmpty( normalized ) ) return "Other";

		var separator = normalized.IndexOf( '/' );
		return separator < 0 ? normalized : normalized[..separator];
	}

	/// <summary>
	/// The second level of a category, such as the game in "Weapon/Half-Life 2". Null if there isn't one.
	/// </summary>
	public static string Section( string category )
	{
		var parts = Normalize( category ).Split( '/' );
		return parts.Length > 1 ? parts[1] : null;
	}

	/// <summary>
	/// The display title for a root category, translated where we have a phrase for it.
	/// </summary>
	public static string Title( string category ) => category?.ToLowerInvariant() switch
	{
		"chair" => "#ui.entity.chair",
		"pickup" => "#ui.entity.pickup",
		"world" => "#ui.entity.world",
		"vehicle" => "#spawnmenu.entity.vehicle",
		"other" => "#spawnmenu.entity.other",
		_ => category
	};

	/// <summary>
	/// Sorts by root category title, with "Other" last.
	/// </summary>
	public static IOrderedEnumerable<T> OrderByCategory<T>( IEnumerable<T> items, Func<T, string> category )
	{
		return items
			.OrderBy( x => string.Equals( category( x ), "Other", StringComparison.OrdinalIgnoreCase ) )
			.ThenBy( x => LocalizedText.Resolve( Title( category( x ) ) ), StringComparer.CurrentCultureIgnoreCase );
	}

	public static bool Matches( string category, string parentCategory, bool includeSubcategories = true )
	{
		var path = Normalize( category );
		var parent = Normalize( parentCategory );

		if ( string.IsNullOrEmpty( parent ) ) return false;
		if ( string.IsNullOrEmpty( path ) ) return string.Equals( parent, "Other", StringComparison.OrdinalIgnoreCase );
		if ( string.Equals( path, parent, StringComparison.OrdinalIgnoreCase ) ) return true;

		return includeSubcategories && path.StartsWith( $"{parent}/", StringComparison.OrdinalIgnoreCase );
	}

	static string Normalize( string category )
	{
		return category?.Trim().Trim( '/' ) ?? "";
	}
}
