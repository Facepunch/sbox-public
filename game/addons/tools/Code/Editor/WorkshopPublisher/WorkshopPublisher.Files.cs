using Sandbox.UI;
using Sandbox.UI.Construct;
using System.IO;
using System.Threading;
using PanelButton = Sandbox.UI.Button;

namespace Editor;

/// <summary>
/// Displays the staged Workshop content and the inputs omitted from a folder upload.
/// </summary>
public sealed partial class WorkshopPublisher
{
	WorkshopContent displayedContent;
	PanelButton refreshFiles;

	async Task PrepareAsync( CancellationToken cancel )
	{
		if ( folder is not null )
		{
			pack ??= await AssetPackContent.PrepareAsync( PackRootPath, folder, cancel, packKind );
			return;
		}

		if ( publisher is not null ) return;
		var prepared = await ProjectPublisher.FromProject( project, cancel: cancel );
		if ( prepared.TotalFileCount == 0 )
			throw new InvalidOperationException( "There are no files to publish. Check the project's publishing settings." );

		prepared.SetWorkshopItem( itemId );
		prepared.SetWorkshopDetails( title.Text.Trim(), addonTypes.Order().ToArray() );
		if ( thumbnail is not null ) await prepared.SetThumbnail( thumbnail );
		await prepared.PrePublish( cancel );
		publisher = prepared;
	}

	void ShowTab( bool showFiles )
	{
		detailsTab.SetClass( "selected", !showFiles );
		filesTab.SetClass( "selected", showFiles );
		body.Style.Display = showFiles ? DisplayMode.None : DisplayMode.Flex;
		files.Style.Display = showFiles ? DisplayMode.Flex : DisplayMode.None;
		if ( !showFiles ) return;

		if ( displayedContent is not null && displayedContent == (pack?.Content ?? publisher?.WorkshopFiles) )
		{
			refreshFiles.Style.Display = published ? DisplayMode.None : DisplayMode.Flex;
			return;
		}

		_ = ReviewAsync();
	}

	async Task ReviewAsync()
	{
		loading = true;
		error = null;
		displayedContent = null;
		files.DeleteChildren( true );
		var loadingLabel = files.Add.Label( "Preparing file list…", "file-loading" );
		UpdateControls();

		try
		{
			await PrepareAsync( lifetime.Token );
			if ( !IsValid ) return;

			var content = pack?.Content ?? publisher.WorkshopFiles;
			var header = files.Add.Panel( "file-summary" );
			header.Add.Label( $"{content.Files.Count:n0} files", "file-count" );
			var bytes = content.Size;
			header.Add.Label( bytes.FormatBytes().ToUpperInvariant() ).Tooltip = $"{bytes:n0} bytes";
			refreshFiles = header.AddChild( new PanelButton( "Refresh", "refresh", "flatbutton", () =>
			{
				if ( uploading || loading || published ) return;
				pack = null;
				publisher = null;
				_ = ReviewAsync();
			} ) );
			refreshFiles.Style.Display = published ? DisplayMode.None : DisplayMode.Flex;

			var columns = files.Add.Panel( "tree-heading" );
			columns.Add.Label( "Staged path" );
			columns.Add.Label( "Size" );

			AddFileTree( files, content );

			if ( pack?.MissingInputs.Count > 0 )
			{
				AddMissingInputs( files, pack.MissingInputs );
			}

			displayedContent = content;
		}
		catch ( OperationCanceledException ) when ( lifetime.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			error = e.Message;
		}
		finally
		{
			loading = false;
			if ( IsValid )
			{
				loadingLabel.Delete( true );
				UpdateControls();
			}
		}
	}

	/// <summary>
	/// Keeps folder state and byte totals when the row scrolls out of the virtual list.
	/// </summary>
	sealed class FileTreeRow( string name, int depth, long size )
	{
		internal readonly string Name = name;
		internal readonly int Depth = depth;
		internal readonly long Size = size;
		internal WorkshopContent.Entry File { get; init; }
		internal List<FileTreeRow> Children { get; init; }
		internal bool Expanded { get; set; }
	}

	static void AddFileTree( Panel parent, WorkshopContent content )
	{
		var roots = BuildDirectory( content.Files.OrderBy( x => x.Name, StringComparer.OrdinalIgnoreCase ), 0, 0 );
		var tree = parent.AddChild<VirtualList>();
		tree.AddClass( "file-tree" );
		tree.ItemHeight = 27;
		tree.OnCreateCell = ( cell, data ) =>
		{
			var row = (FileTreeRow)data;
			if ( row.File is { } file )
			{
				cell.AddClass( "file" );
				cell.Style.PaddingLeft = 26 + row.Depth * 13;
				cell.Tooltip = $"{file.Name}\n{file.Size:n0} bytes";
				cell.Add.Icon( "description" );
				cell.Add.Label( row.Name, "row-name" );
				if ( file.CompiledOnly ) cell.Add.Label( "Compiled only", "compiled" );
				cell.Add.Label( row.Size.FormatBytes().ToUpperInvariant(), "length" );
				return;
			}

			var button = cell.AddChild<PanelButton>();
			button.AddClass( "branch" );
			button.Style.PaddingLeft = 6 + row.Depth * 13;
			var arrow = button.Add.Icon( row.Expanded ? "expand_more" : "chevron_right", "arrow" );
			button.Add.Icon( "folder" );
			button.Add.Label( row.Name, "row-name" );
			button.Add.Label( row.Size.FormatBytes().ToUpperInvariant(), "branch-count" );
			button.AddEventListener( "onclick", () =>
			{
				row.Expanded = !row.Expanded;
				arrow.Text = row.Expanded ? "expand_more" : "chevron_right";
				tree.SetItems( ExpandedRows( roots ) );
			} );
		};

		tree.SetItems( ExpandedRows( roots ) );
	}

	static IEnumerable<FileTreeRow> ExpandedRows( List<FileTreeRow> rows )
	{
		foreach ( var row in rows )
		{
			yield return row;
			if ( !row.Expanded ) continue;

			foreach ( var child in ExpandedRows( row.Children ) )
			{
				yield return child;
			}
		}
	}

	static List<FileTreeRow> BuildDirectory( IEnumerable<WorkshopContent.Entry> entries, int offset, int depth )
	{
		var rows = new List<FileTreeRow>();
		var groups = entries.GroupBy( x =>
		{
			var slash = x.Name.IndexOf( '/', offset );
			return slash >= 0 ? x.Name[offset..slash] : "";
		} ).OrderBy( group => group.Key.Length == 0 );

		foreach ( var group in groups )
		{
			if ( group.Key.Length == 0 )
			{
				foreach ( var file in group )
				{
					rows.Add( new( file.Name[offset..], depth, file.Size ) { File = file } );
				}

				continue;
			}

			// A pack is staged under Assets/<selected folder>. Show that shared path on one row.
			var first = group.First().Name;
			var end = offset + group.Key.Length;
			for ( var next = first.IndexOf( '/', end + 1 ); next >= 0; next = first.IndexOf( '/', end + 1 ) )
			{
				var prefix = first[..(next + 1)];
				if ( !group.All( x => x.Name.StartsWith( prefix, StringComparison.Ordinal ) ) ) break;
				end = next;
			}

			var children = BuildDirectory( group, end + 1, depth + 1 );
			rows.Add( new( first[offset..end], depth, children.Sum( x => x.Size ) )
			{
				Children = children,
				Expanded = depth == 0 && group.Key is "Assets" or "Editor"
			} );
		}

		return rows;
	}

	void AddMissingInputs( Panel parent, IReadOnlyCollection<AssetPackContent.MissingInput> missing )
	{
		var inputs = missing.ToLookup( x => x.Path, x => x.Owner, StringComparer.OrdinalIgnoreCase );

		var drawer = parent.Add.Panel( "input-drawer" );
		AddBranch( drawer, "External or missing inputs", "info", $"{inputs.Count:n0}", false, list =>
		{
			foreach ( var input in inputs.OrderBy( x => x.Key, StringComparer.OrdinalIgnoreCase ) )
			{
				var path = input.Key;
				if ( Path.IsPathFullyQualified( path ) )
				{
					var relative = Path.GetRelativePath( PackRootPath, path ).Replace( '\\', '/' );
					if ( !Path.IsPathRooted( relative ) && !relative.StartsWith( "../" ) ) path = $"{PackRootName}/" + relative;
				}

				AddBranch( list, path, "link", $"{input.Count():n0}", false, owners =>
				{
					foreach ( var owner in input )
					{
						owners.Add.Label( owner, "input-owner" ).Tooltip = owner;
					}
				} ).Tooltip = input.Key;
			}
		} );
	}

	static PanelButton AddBranch( Panel parent, string name, string icon, string count, bool expanded, Action<Panel> populate )
	{
		var button = parent.AddChild<PanelButton>();
		button.AddClass( "branch" );
		var arrow = button.Add.Icon( "chevron_right", "arrow" );
		button.Add.Icon( icon );
		button.Add.Label( name, "row-name" );
		button.Add.Label( count, "branch-count" );
		var children = parent.Add.Panel( "branch-children" );

		void SetExpanded( bool value )
		{
			expanded = value;
			arrow.Text = value ? "expand_more" : "chevron_right";
			children.Style.Display = value ? DisplayMode.Flex : DisplayMode.None;
			if ( value && !children.Children.Any() ) populate( children );
		}

		SetExpanded( expanded );
		button.AddEventListener( "onclick", () => SetExpanded( !expanded ) );
		return button;
	}
}
