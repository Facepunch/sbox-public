namespace Sandbox;

/// <summary>
/// Sets the initial search and display preferences for an asset picker. Wildcards match asset filenames, or relative paths
/// when the pattern contains a slash. The user can edit or clear the search to choose other assets.
/// </summary>
[AttributeUsage( AttributeTargets.Property | AttributeTargets.Field )]
public sealed class AssetHintAttribute : Attribute
{
	/// <summary>
	/// The initial asset search, such as <c>*.water.vmat</c>.
	/// </summary>
	public string Pattern { get; }

	/// <summary>
	/// Opens the asset browser in thumbnail view by default. The picker remembers changes to the view.
	/// </summary>
	public bool PreferThumbnails { get; set; }

	/// <summary>
	/// Suggests assets matching the given search pattern.
	/// </summary>
	public AssetHintAttribute( string pattern = null )
	{
		Pattern = pattern;
	}
}
