using System.Collections.Generic;
using System.Linq;

namespace Sandbox.Mounting;

/// <summary>
/// Represents a directory in the resource tree structure.
/// Contains child directories and resource files.
/// </summary>
[Expose]
public class ResourceFolder
{
	/// <summary>
	/// The name of this directory
	/// </summary>
	public string Name { get; private set; }

	/// <summary>
	/// The full path to this directory
	/// </summary>
	public string Path { get; private set; }

	/// <summary>
	/// Parent directory. Null if this is the root.
	/// </summary>
	public ResourceFolder Parent { get; private set; }

	/// <summary>
	/// Child directories
	/// </summary>
	public List<ResourceFolder> Folders { get; private set; } = new();

	/// <summary>
	/// Resource files in this directory
	/// </summary>
	public List<ResourceLoader> Files { get; private set; } = new();

	/// <summary>
	/// Check if this is the root directory
	/// </summary>
	public bool IsRoot => Parent == null;

	/// <summary>
	/// Get the depth level of this directory (0 for root)
	/// </summary>
	public int Depth
	{
		get
		{
			int depth = 0;
			var current = Parent;
			while ( current != null )
			{
				depth++;
				current = current.Parent;
			}
			return depth;
		}
	}

	private ResourceFolder( string name, string path, ResourceFolder parent )
	{
		Name = name;
		Path = path;
		Parent = parent;
	}

	/// <summary>
	/// Create a root directory
	/// </summary>
	internal static ResourceFolder CreateRoot()
	{
		return new ResourceFolder( "", "", null );
	}

	/// <summary>
	/// Get or create a child directory by name
	/// </summary>
	private ResourceFolder GetOrCreateChild( ReadOnlySpan<char> name )
	{
		foreach ( var folder in Folders )
		{
			if ( name.Equals( folder.Name, StringComparison.OrdinalIgnoreCase ) )
				return folder;
		}

		var childName = name.ToString();
		var childPath = IsRoot ? childName : $"{Path}/{childName}";
		var child = new ResourceFolder( childName, childPath, this );
		Folders.Add( child );
		return child;
	}

	/// <summary>
	/// Add a resource loader to this directory tree, creating intermediate directories as needed
	/// </summary>
	void AddResource( ResourceLoader resource, Dictionary<string, ResourceFolder> folders )
	{
		const string mountPrefix = "mount://";
		var path = resource.Path.AsSpan();
		if ( !path.StartsWith( mountPrefix, StringComparison.Ordinal ) )
			return;

		var afterMount = path[mountPrefix.Length..];
		var firstSlash = afterMount.IndexOf( '/' );
		if ( firstSlash == -1 )
			return;

		var relativePath = afterMount[(firstSlash + 1)..].Trim( '/' );
		if ( relativePath.IsEmpty )
			return;

		var directory = relativePath[..Math.Max( 0, relativePath.LastIndexOf( '/' ) )];
		if ( !folders.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue( directory, out var currentDir ) )
		{
			currentDir = this;
			while ( relativePath.IndexOf( '/' ) is var separator and >= 0 )
			{
				var name = relativePath[..separator];
				if ( !name.IsEmpty )
					currentDir = currentDir.GetOrCreateChild( name );
				relativePath = relativePath[(separator + 1)..];
			}
			folders.Add( directory.ToString(), currentDir );
		}

		// Add the file to the final directory
		currentDir.Files.Add( resource );
		resource.Folder = currentDir;
	}

	/// <summary>
	/// Get all files recursively from this directory and all subdirectories
	/// </summary>
	public IEnumerable<ResourceLoader> GetAllFilesRecursive()
	{
		foreach ( var file in Files )
			yield return file;

		foreach ( var folder in Folders )
		{
			foreach ( var file in folder.GetAllFilesRecursive() )
				yield return file;
		}
	}

	/// <summary>
	/// Build a directory tree from a collection of resource loaders
	/// </summary>
	internal static ResourceFolder BuildTree( IEnumerable<ResourceLoader> resources )
	{
		var root = CreateRoot();
		// Files alongside each other reuse the resolved directory during construction.
		var folders = new Dictionary<string, ResourceFolder>( StringComparer.OrdinalIgnoreCase ) { [""] = root };

		foreach ( var resource in resources )
		{
			root.AddResource( resource, folders );
		}

		return root;
	}

	/// <summary>
	/// Returns true if this directory or any subdirectory contains a resource of the specified type
	/// </summary>
	public bool ContainsType( ResourceType type )
	{
		return Files.Any( f => f.Type == type ) || Folders.Any( d => d.ContainsType( type ) );
	}

}
