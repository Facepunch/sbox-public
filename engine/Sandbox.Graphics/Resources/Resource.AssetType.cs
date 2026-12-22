namespace Sandbox;

public partial class Resource
{
	/// <summary>
	/// Get the icon for this type of asset. This is an icon that is shown in the editor.
	/// </summary>
	public Bitmap GetAssetTypeIcon( int width, int height )
	{
		// cache opportunity at some point
		return CreateAssetTypeIcon( width, height );
	}

	/// <summary>
	/// Create an icon for this type of asset. This is an icon that is shown in the editor.
	/// </summary>
	protected virtual Bitmap CreateAssetTypeIcon( int width, int height )
	{
		return ResourceServices.AssetIcon( this, width, height );
	}

	/// <summary>
	/// Create a simple icon using an icon. This is used by default for asset types.
	/// </summary>
	protected static Bitmap CreateSimpleAssetTypeIcon( string icon, int width, int height, Color? background = default, Color? foreground = default )
	{
		return ResourceServices.SimpleIcon( icon, width, height, background, foreground );
	}
}
