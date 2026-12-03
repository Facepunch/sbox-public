using Sandbox.UI;
using Sandbox.UI.Construct;
using System.IO;
using Entry = Editor.AssetPackInstall.Entry;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using Review = Editor.AssetPackInstall.FileReview;

namespace Editor;

public sealed partial class AssetPackInstaller
{
	// The tree uses pack-relative paths as keys so open folders survive a change of filter.
	sealed record ReviewNode( Entry[] Files, string[] Children );

	readonly Dictionary<string, ReviewNode> reviewNodes = new();
	PanelWindow reviewWindow;
	Sandbox.UI.TreeView<string> reviewTree;
	Sandbox.UI.Tab differentTab;
	Sandbox.UI.Tab toReplaceTab;
	Sandbox.UI.Tab allFilesTab;
	PanelLabel reviewHint;
	PanelLabel reviewSummary;
	IReadOnlyList<Review> displayedReview;
	Dictionary<string, Review> reviewedFiles;

	void OpenFileReview()
	{
		if ( reviewWindow is not null )
		{
			reviewWindow.Focus();
			return;
		}

		reviewWindow = new PanelWindow( $"Review Files — {item.Title}", new Vector2( 640, 480 ) )
		{
			Owner = window,
			Modal = true,
			MinSize = new( 450, 260 ),
			Resizable = true
		};

		var content = reviewWindow.Root.Add.Panel( "editor-window asset-workshop review-content" );
		content.StyleSheet.Load( "/styles/assetworkshop.scss" );
		var tabs = content.AddChild<Sandbox.UI.TabBar>();
		differentTab = tabs.AddTab( "Different" );
		toReplaceTab = tabs.AddTab( "To replace" );
		allFilesTab = tabs.AddTab( "All files", count: pack.Files.Count );
		tabs.SelectTab( review.Any( x => x.Conflict ) ? differentTab : allFilesTab );
		tabs.SelectionChanged += OnReviewTabChanged;

		reviewHint = content.Add.Label( "", "review-hint muted" );
		reviewTree = content.AddChild<Sandbox.UI.TreeView<string>>();
		reviewTree.RowHeight = 28;
		reviewTree.GetChildren = path => reviewNodes[path].Children;
		reviewTree.GetTooltip = GetReviewTooltip;
		reviewTree.ShowCheckboxes = true;
		reviewTree.OnCheckChanged = ToggleReviewNode;
		reviewTree.OnRow = BindReviewRow;
		reviewTree.Open( "" );

		var footer = content.Add.Panel( "footer" );
		reviewSummary = footer.Add.Label( "", "status" );
		footer.AddChild( new PanelButton( "Done", null, "primarybutton", reviewWindow.RequestClose ) );
		reviewWindow.OnCloseRequested = () =>
		{
			reviewWindow = null;
			reviewTree = null;
			differentTab = null;
			toReplaceTab = null;
			allFilesTab = null;
			reviewHint = null;
			reviewSummary = null;
			displayedReview = null;
			reviewedFiles = null;
			reviewNodes.Clear();
			return true;
		};

		RefreshFileReview();
		reviewWindow.MoveToCenter();
		reviewWindow.Focus();
	}

	void OnReviewTabChanged( Sandbox.UI.Tab tab )
	{
		if ( tab is null || reviewTree is null ) return;

		displayedReview = null;
		reviewTree.ScrollOffset = default;
		RefreshFileReview();
	}

	void RefreshFileReview()
	{
		if ( reviewWindow is null || reviewTree is null ) return;

		if ( busy )
		{
			reviewTree.Style.Display = DisplayMode.None;
			reviewHint.AddClass( "empty" );
			reviewHint.Text = "Comparing project files…";
			reviewSummary.Text = "";
			return;
		}

		var conflicts = review.Count( x => x.Conflict );
		differentTab.Count = conflicts;
		toReplaceTab.Count = replace.Count;

		var all = allFilesTab.Selected;
		var added = all ? review.Count( x => x.Local is null ) : 0;
		reviewSummary.Text = all ? $"{added:n0} new · {review.Count - added - conflicts:n0} identical · {conflicts:n0} different" : "";

		// The All files tree belongs to the destination snapshot, even when the install selection changes.
		var treeSource = all ? destinationReview : review;
		if ( displayedReview != treeSource || toReplaceTab.Selected )
		{
			reviewedFiles = all ? destinationReview.ToDictionary( x => x.Entry.Path ) : null;
			var files = all ? pack.Files.ToArray() : review
				.Where( x => x.Conflict && (differentTab.Selected || replace.Contains( x.Entry.Path )) )
				.Select( x => x.Entry ).ToArray();

			reviewNodes.Clear();
			reviewTree.ClearChecks();
			BuildReviewBranch( "", files );
			reviewTree.Roots = files.Length > 0 ? [""] : [];
			displayedReview = treeSource;
		}

		// Each tab shows a different part of the install plan. Include sidecars with their owner.
		foreach ( var (path, node) in reviewNodes )
		{
			var count = 0;
			foreach ( var file in node.Files )
			{
				if ( all ? selected.Contains( file.Owner ) : replace.Contains( file.Path ) ) count++;
			}

			bool? state = count == 0 ? false : count == node.Files.Length ? true : null;
			reviewTree.SetChecked( path, state );
		}

		reviewTree.RebindRows();
		var empty = reviewNodes[""].Files.Length == 0;
		reviewHint.SetClass( "empty", empty );
		reviewTree.Style.Display = empty ? DisplayMode.None : DisplayMode.Flex;
		if ( empty )
		{
			reviewHint.Text = differentTab.Selected ? "No selected files differ from your local copies."
				: toReplaceTab.Selected ? "No local files will be replaced." : "No files to review.";
		}
		else
		{
			reviewHint.Text = all ? "Check files or folders to include in the install."
				: toReplaceTab.Selected ? "Uncheck files or folders to keep their local copies."
				: "Check files or folders to replace their local copies.";
		}
	}

	void BuildReviewBranch( string path, Entry[] files )
	{
		var prefixLength = path.Length == 0 ? 0 : path.Length + 1;
		var children = new List<string>();
		foreach ( var group in files.GroupBy( x => x.Path[prefixLength..].Split( '/', 2 )[0] ) )
		{
			var child = path.Length == 0 ? group.Key : $"{path}/{group.Key}";
			var entries = group.ToArray();
			if ( child == entries[0].Path )
			{
				reviewNodes[child] = new( entries, [] );
			}
			else
			{
				BuildReviewBranch( child, entries );
			}

			children.Add( child );
		}

		// Pack paths are already sorted. Keep that order within folders and within files.
		reviewNodes[path] = new( files, children.OrderByDescending( x => reviewNodes[x].Children.Length > 0 ).ToArray() );
	}

	string GetReviewTooltip( string path )
	{
		if ( path.Length == 0 ) return pack.Root;

		var node = reviewNodes[path];
		if ( allFilesTab.Selected && node.Children.Length == 0 && path != node.Files[0].Owner )
		{
			return $"{path}\nSelected with {node.Files[0].Owner}.";
		}

		return path;
	}

	void BindReviewRow( TreeRow row, string path )
	{
		var node = reviewNodes[path];
		var folder = node.Children.Length > 0;
		var all = allFilesTab.Selected;
		row.Text = path.Length == 0 ? Path.GetFileName( pack.Root ) : Path.GetFileName( path );
		row.IconName = folder ? "folder" : "description";
		row.Checkbox.Tooltip = all ? "Include in install" : "Replace local";

		if ( row.Content.ChildrenCount == 0 ) CreateReviewRowControls( row );

		var file = all && !folder && selected.Contains( node.Files[0].Owner ) ? reviewedFiles.GetValueOrDefault( path ) : null;
		var status = (PanelLabel)row.Content.GetChild( 0 );
		status.Text = folder ? $"{node.Files.Length:n0}" : "";
		if ( all && file is { Conflict: false } )
		{
			status.Text = file.Local is null ? "New" : "Identical";
		}

		var replaceCheck = (Sandbox.UI.Checkbox)row.Content.GetChild( 1 );
		replaceCheck.Style.Display = all && file?.Conflict == true ? DisplayMode.Flex : DisplayMode.None;
		replaceCheck.SetCheckStateWithoutNotify( replace.Contains( path ) );
	}

	void CreateReviewRowControls( TreeRow row )
	{
		row.Content.Add.Label( "", "file-status muted" );
		var policy = row.Content.AddChild<Sandbox.UI.Checkbox>();
		policy.AddClass( "tree-checkbox" );
		policy.LabelText = "Replace local";
		policy.ValueChanged = value =>
		{
			if ( busy ) return;

			var current = reviewTree.GetRowItem( row.RowIndex );
			if ( value ) replace.Add( current );
			else replace.Remove( current );
			RefreshReview();
		};
	}

	void ToggleReviewNode( string path, bool value )
	{
		if ( busy ) return;

		var files = reviewNodes[path].Files;
		if ( allFilesTab.Selected )
		{
			var owners = files.Select( x => x.Owner );
			if ( value ) selected.UnionWith( owners );
			else selected.ExceptWith( owners );

			UpdateSelection();
			RefreshReview();
			return;
		}

		var paths = files.Select( x => x.Path );
		if ( value ) replace.UnionWith( paths );
		else replace.ExceptWith( paths );

		RefreshReview();
	}
}
