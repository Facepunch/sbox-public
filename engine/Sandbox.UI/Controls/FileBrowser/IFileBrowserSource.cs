namespace Sandbox.UI;

/// <summary>
/// Supplies slash-separated paths relative to a browser root. The empty string is the root folder.
/// </summary>
public interface IFileBrowserSource
{
	/// <summary>
	/// Name to display for the root folder.
	/// </summary>
	string RootName { get; }

	/// <summary>
	/// Lists immediate child folders as root-relative paths.
	/// </summary>
	IEnumerable<string> GetFolders( string folder );

	/// <summary>
	/// Lists files as root-relative paths. Include descendants when recursive is true.
	/// </summary>
	IEnumerable<string> GetFiles( string folder, bool recursive );

	/// <summary>
	/// Returns the byte size and last modification time for a visible entry. Either can be unknown.
	/// </summary>
	(long? Size, DateTime? Modified) GetDetails( string path, bool isFolder ) => default;
}

/// <summary>
/// Browses a game filesystem such as FileSystem.Mounted or FileSystem.Data.
/// </summary>
public sealed class FileSystemBrowserSource : IFileBrowserSource
{
	readonly BaseFileSystem fileSystem;

	/// <summary>
	/// Name shown at the top of the folder tree and breadcrumbs.
	/// </summary>
	public string RootName { get; }

	/// <summary>
	/// Uses the supplied filesystem for folder listings and file searches.
	/// </summary>
	public FileSystemBrowserSource( BaseFileSystem fileSystem, string rootName = "Files" )
	{
		this.fileSystem = fileSystem ?? throw new ArgumentNullException( nameof( fileSystem ) );
		RootName = rootName;
	}

	/// <summary>
	/// Gets the folders directly beneath the given path.
	/// </summary>
	public IEnumerable<string> GetFolders( string folder ) => Qualify( folder, fileSystem.FindDirectory( folder ) );

	/// <summary>
	/// Gets files from this folder, optionally including its descendants.
	/// </summary>
	public IEnumerable<string> GetFiles( string folder, bool recursive ) => Qualify( folder, fileSystem.FindFile( folder, recursive: recursive ) );

	/// <summary>
	/// Reads details on demand. A folder has no file size.
	/// </summary>
	public (long? Size, DateTime? Modified) GetDetails( string path, bool isFolder )
	{
		try
		{
			var modified = fileSystem.GetLastWriteTime( path );
			return (isFolder ? null : fileSystem.FileSize( path ), modified == default ? null : modified);
		}
		catch ( System.IO.IOException )
		{
			// The entry can disappear between listing the folder and drawing its row.
			return default;
		}
	}

	static IEnumerable<string> Qualify( string folder, IEnumerable<string> names )
	{
		return string.IsNullOrEmpty( folder ) ? names : names.Select( name => $"{folder}/{name}" );
	}
}
