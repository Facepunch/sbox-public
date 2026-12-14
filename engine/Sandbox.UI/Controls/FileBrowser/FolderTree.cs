using System.Collections.ObjectModel;
using System.IO;

namespace Sandbox.UI;

/// <summary>
/// A virtualized tree of independently browsable file sources.
/// </summary>
public sealed class FolderTree : Panel
{
	sealed record Folder( IFileBrowserSource Source, string Path );

	readonly Dictionary<Folder, Folder[]> children = new();
	TreeView<Folder> tree;

	/// <summary>
	/// Called when a folder is selected. SelectedSource identifies the root the path belongs to.
	/// </summary>
	public Action<string> OnFolderSelected { get; set; }

	/// <summary>
	/// Supplies a material icon and optional tint for each folder. The root path is empty.
	/// </summary>
	public Func<IFileBrowserSource, string, (string Icon, Color? Tint)> GetFolderIcon
	{
		get;
		set
		{
			field = value;
			tree?.Refresh();
		}
	}

	/// <summary>
	/// Source containing the current selection.
	/// </summary>
	public IFileBrowserSource SelectedSource { get; private set; }

	/// <summary>
	/// Convenience for a tree with a single root. In a multi-root tree this returns the first root.
	/// </summary>
	public IFileBrowserSource Source
	{
		get => Roots.FirstOrDefault();
		set => SetRoots( value is null ? [] : [value] );
	}

	/// <summary>
	/// File sources shown at the top level, in display order.
	/// </summary>
	public ReadOnlyCollection<IFileBrowserSource> Roots { get; private set; } = Array.AsReadOnly( Array.Empty<IFileBrowserSource>() );

	/// <summary>
	/// Replaces the top-level sources. Each root has its own paths, expansion and selection identity.
	/// </summary>
	public void SetRoots( params IFileBrowserSource[] sources )
	{
		var roots = sources.Distinct().ToArray();
		if ( roots.Contains( null ) ) throw new ArgumentException( "A folder root needs a source.", nameof( sources ) );
		if ( Roots.SequenceEqual( roots ) ) return;

		Roots = Array.AsReadOnly( roots );
		SelectedSource = null;
		tree?.Delete( true );
		children.Clear();
		tree = null;
		if ( roots.Length == 0 ) return;

		var folders = roots.Select( source => new Folder( source, string.Empty ) ).ToArray();
		tree = AddChild( new TreeView<Folder>
		{
			Roots = folders,
			GetChildren = GetFolders,
			GetParent = folder => folder.Path.Length == 0 ? null : new Folder( folder.Source, folder.Path[..Math.Max( 0, folder.Path.LastIndexOf( '/' ) )] ),
			OnSelect = folder =>
			{
				SelectedSource = folder.Source;
				OnFolderSelected?.Invoke( folder.Path );
			},
			OnRow = ( row, folder ) =>
			{
				row.Text = folder.Path.Length == 0 ? folder.Source.RootName : Path.GetFileName( folder.Path );
				var (icon, tint) = GetFolderIcon?.Invoke( folder.Source, folder.Path ) ?? ("folder", null);
				row.IconName = icon;
				row.Icon.Style.FontColor = tint;
			}
		} );
		tree.Style.FlexGrow = 1;
		if ( folders.Length == 1 ) tree.Open( folders[0] );
	}

	Folder[] GetFolders( Folder folder )
	{
		if ( !children.TryGetValue( folder, out var paths ) )
		{
			paths = folder.Source.GetFolders( folder.Path ).Order( StringComparer.OrdinalIgnoreCase ).Select( path => new Folder( folder.Source, path ) ).ToArray();
			children.Add( folder, paths );
		}

		return paths;
	}

	/// <summary>
	/// Reveals a folder in the selected root, or the first root when nothing is selected.
	/// </summary>
	public void SelectFolder( string path ) => SelectFolder( SelectedSource ?? Source, path );

	/// <summary>
	/// Reveals a folder in the specified root.
	/// </summary>
	public void SelectFolder( IFileBrowserSource source, string path )
	{
		if ( Roots.Contains( source ) ) tree.Select( new Folder( source, path ) );
	}

	/// <summary>
	/// Reads the visible branches and their icons again.
	/// </summary>
	public void Refresh()
	{
		children.Clear();
		tree?.Refresh();
	}
}
