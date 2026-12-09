using System.IO;

namespace Editor;

/// <summary>
/// A flat view of local assets across the project and its mounted content.
/// </summary>
public record EverythingLocation : LocalAssetBrowser.Location, IFileBrowserSource
{
	internal AssetType AssetTypeFilter { get; init; }

	public override bool IsAggregate => true;

	public EverythingLocation() : base( "Everything", "Public" )
	{
		Path = "@everything";
	}

	public override bool CanGoUp() => false;
	public override IEnumerable<LocalAssetBrowser.Location> GetDirectories() => Enumerable.Empty<LocalAssetBrowser.Location>();

	/// <summary>
	/// Lists source files by name for the widget asset browser.
	/// </summary>
	public override IEnumerable<FileInfo> GetFiles() => GetAssets().OrderBy( asset => asset.Name ).Select( asset => new FileInfo( asset.AbsolutePath ) );

	string IFileBrowserSource.RootName => Name;
	IEnumerable<string> IFileBrowserSource.GetFolders( string folder ) => [];
	IEnumerable<string> IFileBrowserSource.GetFiles( string folder, bool recursive ) => GetAssets().Select( asset => asset.RelativePath ).Distinct( StringComparer.OrdinalIgnoreCase );

	IEnumerable<Asset> GetAssets()
	{
		var menuProject = EditorUtility.Projects.GetAll().FirstOrDefault( x => x.Config.Ident == "menu" );
		string menuPath = menuProject?.GetAssetsPath().NormalizeFilename( false );

		foreach ( var asset in AssetSystem.All )
		{
			if ( AssetTypeFilter is not null && asset.AssetType != AssetTypeFilter ) continue;
			var path = asset.AbsolutePath;
			if ( string.IsNullOrEmpty( path ) ) continue;

			bool isCloud = path.Contains( ".sbox/cloud/" );
			if ( isCloud ) continue;

			if ( menuPath is not null && menuProject != Project.Current )
			{
				bool isMenu = path.StartsWith( menuPath );
				if ( isMenu ) continue;
			}

			yield return asset;
		}
	}
}
