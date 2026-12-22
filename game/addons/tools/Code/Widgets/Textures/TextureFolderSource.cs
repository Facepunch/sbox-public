namespace Editor;

/// <summary>
/// Shows only the files accepted by a texture source and the folders that lead to them.
/// </summary>
public sealed class TextureFolderSource( FileSystemBrowserSource assets, Func<string, bool> includeFile ) : IFileBrowserSource
{
	sealed class Folder( string path )
	{
		internal string Path { get; } = path;
		internal List<string> Children { get; } = [];
		internal List<string> Files { get; } = [];
	}

	readonly Dictionary<string, Folder> folders = new( StringComparer.OrdinalIgnoreCase );
	bool indexed;

	string IFileBrowserSource.RootName => assets.RootName;

	IEnumerable<string> IFileBrowserSource.GetFiles( string folder, bool recursive )
	{
		EnsureIndex();
		if ( !folders.TryGetValue( folder, out var entry ) ) return [];
		if ( !recursive ) return entry.Files;

		var prefix = entry.Path.Length == 0 ? "" : entry.Path + "/";
		return folders.Values.Where( f => f == entry || f.Path.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ).SelectMany( f => f.Files );
	}

	IEnumerable<string> IFileBrowserSource.GetFolders( string folder )
	{
		EnsureIndex();
		return folders.TryGetValue( folder, out var entry ) ? entry.Children : [];
	}

	(long? Size, DateTime? Modified) IFileBrowserSource.GetDetails( string path, bool isFolder ) => assets.GetDetails( path, isFolder );

	internal void Refresh() => indexed = false;

	/// <summary>Resolve a saved location to the closest folder that still contains textures.</summary>
	public string NearestFolder( string folder )
	{
		if ( string.IsNullOrEmpty( folder ) ) return "";
		EnsureIndex();
		while ( folder.Length > 0 )
		{
			if ( folders.TryGetValue( folder, out var entry ) ) return entry.Path;
			folder = ParentFolder( folder );
		}
		return "";
	}

	/// <summary>Build the folder index once, before handing this source to a browser.</summary>
	public void EnsureIndex()
	{
		if ( indexed ) return;
		folders.Clear();
		folders.Add( "", new Folder( "" ) );

		// Mounts can spell the same folder differently. Keep the original file path for loading.
		foreach ( var path in assets.GetFiles( "", true ).Where( includeFile ) )
		{
			GetOrAddFolder( ParentFolder( path ) ).Files.Add( path );
		}
		indexed = true;
	}

	Folder GetOrAddFolder( string path )
	{
		if ( folders.TryGetValue( path, out var existing ) ) return existing;

		var parent = GetOrAddFolder( ParentFolder( path ) );
		var name = System.IO.Path.GetFileName( path );
		var folder = new Folder( parent.Path.Length == 0 ? name : $"{parent.Path}/{name}" );
		folders.Add( path, folder );
		parent.Children.Add( folder.Path );
		return folder;
	}

	static string ParentFolder( string path ) => path[..Math.Max( 0, path.LastIndexOf( '/' ) )];
}
