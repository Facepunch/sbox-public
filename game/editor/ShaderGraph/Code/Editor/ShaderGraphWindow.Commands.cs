using Editor.Graphs;
using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	internal static bool SnapNodes = EditorCookie.Get( "ShaderGraph.SnapNodes", false );
	internal static bool GridWires = EditorCookie.Get( "ShaderGraph.GridWires", false );
	private Panel confirmation;
	private UI.Button saveButton, undoButton, redoButton, addButton, groupButton, findButton, frameButton, blackboardButton;
	private UI.Button targetButton;
	private UI.Menu undoMenu, redoMenu;
	private (string Undo, string Redo)? historyActions;
	private UI.Toolbar breadcrumbs;

	private void Find() => Current?.Run( () => Current.Find( findButton ) );

	internal void Hint( string text )
	{
		if ( text == null ) UpdateStatus();
		else hint.Text = hint.Tooltip = text;
	}

	// Refresh delegates after hotload without disturbing the documents or the rendered scene.
	[EditorEvent.Hotload]
	private static void OnHotload() => instance?.RefreshCommands();

	private void RefreshCommands()
	{
		if ( closing || menu is not { IsValid: true } ) return;
		menu.CloseAll();
		menu.DeleteChildren( true );
		bar.DeleteChildren( true );
		controls.DeleteChildren( true );
		BuildMenus();
	}

	private void NewTemplate( string name ) => Create( ".shdrgrph", () => GraphTemplates.Create( name ) );
	private void NewSurface() => Create( ".shdrgrph", () => GraphDocument.Create() );
	private void NewSky() => Create( ".shdrgrph", GraphDocument.CreateSky );
	private void NewPostProcess() => Create( ".shdrgrph", GraphDocument.CreatePostProcess );
	private void NewFunction() => Create( ".shdrfunc", () => GraphDocument.CreateFunction( "Input", "Result", 1, null, out _ ) );

	private void BuildMenus()
	{
		var file = menu.AddMenu( "File" );
		file.AddOption( "New Surface Graph...", "add", NewSurface ).Shortcut = "Ctrl+N";
		file.AddOption( "New Sky Graph...", "wb_twilight", NewSky );
		file.AddOption( "New Post-Process Graph...", "filter", NewPostProcess );
		file.AddOption( "New Function...", "functions", NewFunction );
		var templates = file.AddMenu( "New From Template", "dashboard" );
		foreach ( var name in GraphTemplates.Names )
			templates.AddOption( name + "...", "add", () => NewTemplate( name ) );
		file.AddOption( "Open...", "folder_open", PickGraph ).Shortcut = "Ctrl+O";
		var recent = file.AddMenu( "Recent Files", "history" );
		recent.AboutToShow += m =>
		{
			m.Clear();
			foreach ( var path in RecentFiles )
				m.AddOption( path, () => _ = OpenGraph( path ) );
			if ( !m.HasOptions )
			{
				m.AddOption( "No recent files" ).Enabled = false;
				return;
			}

			m.AddSeparator();
			m.AddOption( "Clear Recent Files...", "delete_sweep", () =>
			{
				ProjectCookie.Set( RecentFilesKey, new List<string>() );
				start?.Delete( true );
				start = null;
				ShowStartIfEmpty();
			} );
		};
		file.AddMenu( "Recover Unsaved Graph", "restore" ).AboutToShow += RecoveryMenu;
		file.AddSeparator();
		Command( file, "Save", "save", () => Save(), "Ctrl+S" );
		Command( file, "Create Material...", "texture", CreateMaterial, enabled: page => page.Document.CanCreateMaterial );
		Command( file, "Save As...", "save_as", () => Save( saveAs: true ), "Ctrl+Shift+S" );
		Command( file, "Save All Open Graphs", "save", SaveAll, enabled: _ => documents.Values.All( page => page.PendingEdit == null ) );
		file.AddSeparator();
		Command( file, "Save and Open Shader", "code", OpenShader, enabled: p => !p.IsFunction );
		Command( file, "Copy Shader Source", "content_copy", CopyShader, enabled: p => !p.IsFunction );
		file.AddSeparator();
		Command( file, "Close Tab", "close", CloseTab, "Ctrl+W" );
		file.AddOption( "Close Window", "close", window.RequestClose );

		var edit = menu.AddMenu( "Edit" );
		historyActions = null;
		undoMenu = edit.AddOption( "Undo", "undo", Undo );
		undoMenu.Shortcut = "Ctrl+Z";
		redoMenu = edit.AddOption( "Redo", "redo", Redo );
		redoMenu.Shortcut = "Ctrl+Y";
		edit.AboutToShow += _ => UpdateHistory();
		edit.AddSeparator();
		Command( edit, "Find in Graph", "search", Find, "Ctrl+F" );
		Command( edit, "Select All", "select_all", () => Current?.SelectAll(), "Ctrl+A", p => p.CanSelectAll );
		Command( edit, "Add Node", "add", () => Current?.AddNode(), "Shift+A" );
		var quick = edit.AddMenu( "Quick Add", "keyboard" );
		quick.AboutToShow += _ =>
		{
			quick.Clear();
			NodeShortcuts( quick );
		};
		Command( edit, "Add Function...", "functions", PickFunction );
		edit.AddSeparator();
		AddSelectionCommands( edit );
		edit.AddSeparator();
		var selectUnused = edit.AddOption( "Select Unused on This Level", "select_all", () => Current?.Unused( false ) );
		var removeUnused = edit.AddOption( "Remove Unused in Document", "delete_sweep", () => Current?.Unused( true ) );
		edit.AboutToShow += _ =>
		{
			var unused = Current?.Document.UnusedNodes() ?? [];
			selectUnused.Enabled = unused.Any( n => n.GroupId == Current.Level );
			removeUnused.Enabled = unused.Length > 0;
		};

		var view = menu.AddMenu( "View" );
		Command( view, "Find Function Usages", "manage_search", FindUsages, enabled: p => p.IsFunction );
		Command( view, "Find Open Tab", "tab", FindTab, "Ctrl+P", _ => documents.Count > 1 );
		Command( view, "Frame Selection or Graph", "center_focus_strong", () => Current?.Frame(), "F", p => p.HasNodes );
		view.AddOption( "Snap Nodes to Grid", enabled =>
		{
			SnapNodes = enabled;
			EditorCookie.Set( "ShaderGraph.SnapNodes", enabled );
			foreach ( var page in documents.Values ) page.ApplyGridSettings();
		} ).Checked = SnapNodes;
		view.AddOption( "Grid-Aligned Wires", enabled =>
		{
			GridWires = enabled;
			EditorCookie.Set( "ShaderGraph.GridWires", enabled );
			foreach ( var page in documents.Values ) page.ApplyGridSettings();
		} ).Checked = GridWires;
		var dotGrid = view.AddOption( "Dot Grid", value => GraphCanvas.DotGrid = value );
		view.AboutToShow += _ => dotGrid.Checked = GraphCanvas.DotGrid;
		var simplify = view.AddOption( "Simplify Nodes When Zoomed Out", value => GraphCanvas.SimplifyNodes = value );
		view.AboutToShow += _ => simplify.Checked = GraphCanvas.SimplifyNodes;
		Command( view, "Shader Statistics", "bar_chart", ShowStatistics, enabled: _ => !statistics.Disabled );
		Command( view, "Graph Problems", "fact_check", ShowProblems, "Ctrl+Shift+M", _ => !problems.Disabled );
		Command( view, "Preview", "visibility", () => ShowDock( "preview" ) );
		Command( view, "Blackboard", "tune", () => ShowDock( "blackboard" ) );
		Command( view, "Properties", "edit", () => ShowDock( "properties" ) );
		Command( view, "Restore Default Layout", "restart_alt", () => { desktop.DockAll(); DefaultLayout(); } );

		bar.AddButton( "", "folder_open", PickGraph ).Tooltip = "Open graph or function (Ctrl+O)";
		saveButton = bar.AddButton( "", "save", () => Save() );
		saveButton.Tooltip = "Save graph and generated shader (Ctrl+S)";
		bar.AddSeparator();
		undoButton = bar.AddButton( "", "undo", Undo );
		redoButton = bar.AddButton( "", "redo", Redo );
		bar.AddSeparator();
		addButton = bar.AddButton( "Add Node", "add", () => Current?.AddNode( addButton ) );
		addButton.Tooltip = "Search for a node to add at the center of the view (Shift+A).";
		groupButton = bar.AddButton( "", "folder", () => Current?.ChangeSelection( "Group" ) );
		groupButton.Tooltip = "Group selected nodes (Ctrl+G)";
		breadcrumbs = bar.AddChild<UI.Toolbar>();
		// This strip is inside a toolbar that already provides the outer padding.
		breadcrumbs.Style.Padding = 0;
		breadcrumbs.Style.FlexShrink = 1;
		ShowGroupPath();
		bar.AddSpacer();
		blackboardButton = bar.AddButton( "", "tune", () => ShowDock( "blackboard" ) );
		blackboardButton.Tooltip = "Open the blackboard to edit parameters and add references.";
		findButton = bar.AddButton( "", "search", Find );
		findButton.Tooltip = "Find nodes and parameters in this graph (Ctrl+F)";
		frameButton = bar.AddButton( "", "center_focus_strong", () => Current?.Frame() );
		frameButton.Tooltip = "Frame selection or entire graph (F)";

		BuildPreviewControls( controls );
		// A long connection hint or diagnostic must not reduce the height of the canvas.
		hint.Style.WhiteSpace = WhiteSpace.NoWrap;
		hint.Style.TextOverflow = TextOverflow.Ellipsis;
		hint.Style.Overflow = OverflowMode.Hidden;
		statistics ??= status.AddRight( new UI.Button( "", "bar_chart", ShowStatistics ) );
		statistics.Tooltip = "Compile the current graph and inspect shader statistics without saving.";
		if ( problems == null )
			problems = status.AddRight( new UI.Button( "Check graph", "fact_check", ShowProblems ) );
		UpdateToolbar();
	}

	// Evaluate menu-only checks (including function extraction) only when the menu opens.
	private void Command( UI.Menu parent, string title, string icon, Action run, string shortcut = null, Func<GraphPage, bool> enabled = null )
	{
		var option = parent.AddOption( title, icon, run );
		option.Shortcut = shortcut;
		parent.AboutToShow += _ => option.Enabled = Current is {} page && (enabled == null || enabled( page ));
	}

	private void AddSelectionCommands( UI.Menu edit )
	{
		var arrange = edit.AddMenu( "Arrange Selection", "auto_awesome_mosaic" );
		void Add( string title, string icon, Arrangement mode ) =>
			Command( arrange, title, icon, () => Current?.Arrange( mode ), enabled: page => page.CanArrange( mode ) );
		Add( "Auto Layout", "account_tree", Arrangement.Layout );
		Add( "Align Left", "align_horizontal_left", Arrangement.Left );
		Add( "Align Top", "align_vertical_top", Arrangement.Top );
		Add( "Distribute Horizontally", "horizontal_distribute", Arrangement.Horizontal );
		Add( "Distribute Vertically", "vertical_distribute", Arrangement.Vertical );
		Add( "Straighten Wires", "horizontal_rule", Arrangement.Straighten );
		Command( edit, "Rename", "edit", Rename, "F2", CanRename );
		Command( edit, "Comment Selection", "notes", () => Current?.CommentSelection(), "Shift+C", p => p.CanCommentSelection );
		Command( edit, "Remove from Comment", "link_off", () => Current?.RemoveFromComment(), "Alt+P", p => p.CanRemoveFromComment );
		Command( edit, "Group", "folder", () => Current?.ChangeSelection( "Group" ), "Ctrl+G", p => p.CanEditSelection );
		Command( edit, "Ungroup", "folder_open", () => Current?.ChangeSelection( "Ungroup" ), "Ctrl+Shift+G", p => p.CanUngroup );
		Command( edit, "Extract Selection to Function...", "call_split", ExtractFunction, enabled: p => p.Document.CanExtract( p.Selection ) );
		Command( edit, "Duplicate", "content_copy", () => Current?.ChangeSelection( "Duplicate" ), "Ctrl+D", p => p.CanEditSelection );
		Command( edit, "Dissolve", "linear_scale", () => Current?.ChangeSelection( "Dissolve" ), "Shift+X", p => p.CanEditSelection );
		Command( edit, "Delete", "delete", () => Current?.ChangeSelection( "Delete" ), "Delete", p => p.CanDeleteSelection );
	}

	internal void ShowNodeMenu( NodeItem node )
	{
		if ( Current is not {} page || node is not NodeView item ) return;
		var context = new UI.Menu();
		if ( page.SelectionCount == 1 )
		{
			var type = page.Document.Describe( item.Model );
			if ( (type is { Outputs.Length: > 0 } || item.Model.Kind == "CustomSlang") && item.Model.Kind is not ("Reroute" or GraphDocument.GroupType) )
			{
				var preview = context.AddOption( page.ShowsPreview( item.Model ) ? "Hide Node Preview" : "Show Node Preview", "preview", () => page.TogglePreview( item ) );
				preview.Enabled = type is { Outputs.Length: > 0 };
			}
			if ( type is { CanCreate: true } )
			{
				var starred = GraphPage.IsFavourite( type.Name );
				context.AddOption( starred ? "Remove from Favourites" : "Add to Favourites", starred ? "star" : "star_border",
					() => GraphPage.ToggleFavourite( type.Name ) );
				NodeShortcuts( context.AddMenu( "Assign Shortcut", "keyboard" ), type );
			}
			if ( page.Document.CanReplace( item.Model ) )
			{
				context.AddOption( "Replace Node...", "swap_horiz", () => page.Replace( item.Model ) );
				Command( context, item.Model.Bypass.Length == 0 ? "Mute Node" : "Unmute Node", "block", page.ToggleMute, "M",
					p => item.Model.Bypass.Length != 0 || p.Document.BypassPort( item.Model ) != null );
			}
			if ( item.Model.Kind == GraphDocument.GroupType )
				Command( context, "Edit Group", "folder_open", page.EnterSelection, "Alt+Down" );
		}
		if ( item.Model.Kind == "SubgraphNode" )
		{
			var broken = GraphPage.MissingFunctionFile( item.Model );
			if ( page.SelectionCount == 1 )
				context.AddOption( "Open Function", "functions", () => _ = OpenGraph( item.Model.FunctionPath ) ).Enabled = !broken;
			if ( broken ) context.AddOption( "Relocate Function...", "drive_file_move", page.RelocateFunctions );
		}
		Command( context, "Frame Selection", "center_focus_strong", page.Frame, "F" );
		context.AddSeparator();
		Command( context, "Cut", "content_cut", () => page.CopySelection( true ), "Ctrl+X", p => p.CanEditSelection );
		Command( context, "Copy", "content_copy", () => page.CopySelection( false ), "Ctrl+C", p => p.CanEditSelection );
		context.AddSeparator();
		AddSelectionCommands( context );
		context.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private void Undo() => Current?.Replay( false );
	private void Redo() => Current?.Replay( true );

	private void UpdateHistory()
	{
		var actions = Current?.Document.History.ActionNames ?? default;
		if ( historyActions == actions ) return;
		historyActions = actions;
		Update( undoMenu, undoButton, "Undo", actions.Undo );
		Update( redoMenu, redoButton, "Redo", actions.Redo );

		static void Update( UI.Menu item, UI.Button button, string command, string action )
		{
			item.Enabled = action != null;
			button.Disabled = action == null;
			item.Text = action == null ? command : $"{command} {action}";
			button.Tooltip = $"{item.Text} ({item.Shortcut})";
		}
	}

	private void UpdateToolbar()
	{
		var page = Current;
		UpdateHistory();
		UpdateSelectionCommands();
		saveButton.Disabled = addButton.Disabled = findButton.Disabled = blackboardButton.Disabled = page == null;
		bool sky = page?.Document.Domain == NodeDomain.Sky;
		viewport.Tooltip = sky
			? "Drag to look around. Scroll to zoom. Double-click to reset the field of view."
			: "Drag to orbit. Ctrl-drag horizontally to rotate the model under the lights. Scroll to zoom. Double-click to frame. Drop a model or a material that uses this shader.";
		previewFrameButton.Tooltip = sky ? "Reset field of view" : "Frame preview model";
		foreach ( var button in controls.Children.OfType<UI.Button>() )
			button.Disabled = page == null || button == modelButton && sky;
		resetRotationButton.Style.Display = sky ? DisplayMode.None : DisplayMode.Flex;
	}

	internal void UpdateSelectionCommands()
	{
		UpdateStatus();
		var page = Current;
		groupButton.Disabled = page?.CanEditSelection != true;
		frameButton.Disabled = page?.HasNodes != true;
	}

	internal void ShowGroupPath()
	{
		breadcrumbs.DeleteChildren( true );
		Current?.BuildGroupPath( breadcrumbs );
	}

	internal void ShowTarget( string label )
	{
		targetButton.Text = label ?? "Graph output";
		targetButton.Icon = label == null ? "account_tree" : "visibility";
		targetButton.Tooltip = label ?? "Select nodes to preview their outputs without changing any connections.";
	}

	private void PopulateTargets( UI.Menu menu )
	{
		menu.Clear();
		if ( Current is not {} page ) return;
		var preview = page.Preview;
		bool listed = false;
		Add( "Graph output", null, null );
		foreach ( var (label, node, port) in page.PreviewOutputs() ) Add( label, node, port );
		if ( preview.ShowingMaterial ) menu.AddOption( preview.TargetLabel, "check", null ).Enabled = false;
		else if ( !listed ) Add( preview.TargetLabel, preview.Target.Node, preview.Target.Port );
		else if ( preview.Target.Node == null && !page.Selection.Any() && !page.IsFunction )
			menu.AddOption( "Select a node to see its outputs" ).Enabled = false;

		menu.AddSeparator();
		if ( page.Document.HasSurfaceSettings )
			menu.AddOption( "Preview Material...", "texture", () => PreviewMaterial( page ) ).Tooltip =
				"Show a saved material using this shader. Choose Graph output to return to live edits.";
		var compare = menu.AddOption( viewport.Comparing ? "Stop Comparing" : "Compare with Current Frame", "compare", Compare );
		compare.Enabled = viewport.Comparing || viewport.CanSample;
		compare.Tooltip = "Freeze the left side, then edit the graph and drag across the preview to compare.";
		var inspect = menu.AddOption( viewport.Inspecting ? "Stop Inspecting Pixels" : "Inspect Pixels", "colorize", viewport.Inspect );
		inspect.Enabled = viewport.Inspecting || viewport.CanSample;
		inspect.Tooltip = "Click in the preview to see linear channel values and the world-space mesh normal.";
		var bake = menu.AddMenu( "Bake Texture", "image" );
		bake.Enabled = !preview.ShowingMaterial;
		bake.Tooltip = "Save the selected socket or surface albedo to a new linear PNG. Post effects capture the scene.";
		foreach ( int size in new[] { 256, 512, 1024, 2048, 4096 } )
			bake.AddOption( $"{size} x {size}...", () => Bake( page, size ) );

		void Add( string label, string node, string port )
		{
			bool active = preview.IsWatching( node, port );
			listed |= active;
			menu.AddOption( label, active ? "check" : node == null ? "account_tree" : "visibility",
				() => preview.Watch( node, port ) );
		}
	}

	private UI.Button modelButton;
	private UI.Button previewFrameButton;
	private UI.Button resetRotationButton;

	private void BuildPreviewControls( UI.Toolbar controls )
	{
		var targets = new UI.Menu();
		targets.AboutToShow += PopulateTargets;
		targetButton = controls.AddMenu( "Graph output", "account_tree", targets );
		targetButton.Style.FlexShrink = 1;
		targetButton.Style.MinWidth = 0;
		targetButton.StyleSheet.AddInline( """
			.icon, .toolbar-chevron { flex-shrink: 0; }
			.button-text { white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
			""", "shadergraph-preview-target" );
		ShowTarget( Current?.Preview.TargetLabel );
		controls.AddSpacer();
		// Leave the available width to the target name, even at the minimum dock size.
		UI.Button Tool( string icon, Action action = null )
		{
			var button = controls.AddButton( "", icon, action );
			button.Style.Width = 28;
			button.Style.Padding = 0;
			return button;
		}

		var refresh = Tool( "refresh", () => Current?.Preview.Playback.Compile() );
		refresh.Tooltip = "Compile pending preview changes. Turn off Auto compile in Preview settings for manual updates.";
		var models = Tool( "view_in_ar" );
		modelButton = models;
		models.Tooltip = "Choose a preview shape or a custom model.";
		models.AddEventListener( "onclick", () =>
		{
			if ( Current is not {} page ) return;
			var popup = new GraphPopup( models, 184, alignRight: true );
			popup.AddClass( "dropdown" );
			var current = PreviewPrimitive.Find( page.Document.PreviewModel );
			foreach ( var shape in PreviewPrimitive.Shapes )
			{
				var option = popup.AddOption( shape.Title, current == shape ? "check" : shape.Icon, () =>
				{
					if ( current != shape ) page.SetPreviewModel( shape.Key );
				} );
				option.Tooltip = shape.Help;
				option.AddClass( "row" );
			}
			var custom = popup.AddOption( "Custom Model...", current == null ? "check" : "folder_open", () => PickPreviewModel( page ) );
			custom.AddClass( "row" );
			custom.Tooltip = current == null ? page.Document.PreviewModel : "Choose a model from your project, mounted games or the cloud.";
		} );
		var settings = Tool( "tune" );
		settings.Tooltip = "Preview settings";
		settings.AddEventListener( "onclick", () => PreviewSettings( settings ) );
		resetRotationButton = Tool( "rotate_left", () => Current?.Preview.SetModelYaw( 0 ) );
		resetRotationButton.Tooltip = "Reset model rotation. Ctrl-drag horizontally in the preview to rotate the model.";
		previewFrameButton = Tool( "center_focus_strong", () => Current?.Preview.FrameModel() );
	}

	private async Task<string> PickOpenFile( string filters )
	{
		if ( closing ) return null;
		try { return await window.PickOpenFile( Project.Current.GetAssetsPath(), filters ); }
		catch ( Exception error )
		{
			Report( error );
			return null;
		}
	}

	private void PickPreviewModel( GraphPage page )
	{
		var picker = AssetPicker.Create( null, AssetType.Model );
		picker.Title = "Select Preview Model";
		picker.OnAssetPicked = assets =>
		{
			if ( !closing && Current == page && assets is [var asset] )
				page.SetPreviewModel( asset.Path );
		};
		picker.ShowFor( this );
		if ( PreviewPrimitive.Find( page.Document.PreviewModel ) == null )
			picker.SetSelection( page.Document.PreviewModel );
	}

	private async void Compare()
	{
		try { await viewport.Compare(); }
		catch ( Exception e ) { if ( !closing ) Report( e ); }
	}

	private async void PreviewMaterial( GraphPage page, string path = null )
	{
		try
		{
			path ??= await PickOpenFile( "Materials|vmat;vmat_c" );
			if ( !closing && Current == page && !string.IsNullOrEmpty( path ) )
				await page.Preview.ShowMaterial( path, page.FilePath );
		}
		catch ( Exception e ) { if ( !closing ) Report( e ); }
	}

	private async void Bake( GraphPage page, int size )
	{
		try
		{
			var (node, port) = page.Preview.Target;
			var seconds = page.Preview.Playback.Seconds;
			var path = await window.PickSaveFile( Path.ChangeExtension( page.FilePath, ".png" ), "Texture|png" );
			if ( closing || !page.IsOpen || string.IsNullOrWhiteSpace( path ) ) return;
			if ( !path.EndsWith( ".png", StringComparison.OrdinalIgnoreCase ) ) path += ".png";
			await GraphAssets.Bake( page.FilePath, path, size, node, port, seconds );
			if ( !closing ) status.ShowMessage( $"Baked {Path.GetFileName( path )}", 3 );
		}
		catch ( Exception e ) { if ( !closing ) Report( e ); }
	}

	private void DropPreviewModel( PanelEvent e )
	{
		if ( Current is not {} page || e is not DropEvent { Files.Count: 1 } drop ) return;
		var file = drop.Files[0];
		var extension = Path.GetExtension( file )?.ToLowerInvariant();
		bool material = extension is ".vmat" or ".vmat_c";
		if ( page.Document.Domain == NodeDomain.Sky ) return;
		if ( material ? !page.Document.HasSurfaceSettings : extension is not (".vmdl" or ".vmdl_c") ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();
		if ( !drop.IsDrop ) return;
		if ( material ) PreviewMaterial( page, file );
		else page.UseModelAsset( file );
	}

	private void ShowDock( string id )
	{
		var preview = id == "preview";
		Panel panel = preview ? viewport : id == "blackboard" ? blackboard : properties;
		var host = panel.Ancestors.OfType<DockHost>().FirstOrDefault() ?? docks;
		if ( host.IsOpen( id ) ) host.Activate( id );
		else if ( id == "blackboard" && host.IsOpen( "properties" ) ) host.Dock( id, "properties" );
		else host.Dock( id, position: preview ? DockPosition.Top : DockPosition.Bottom, fraction: preview ? 0.58f : 0.42f );
		if ( host != docks ) PanelWindow.FromPanel( host )?.Focus();
	}

	private void PickGraph()
	{
		var picker = new AssetPickers.GenericPicker( null,
			[AssetType.FromExtension( "shdrgrph" ), AssetType.FromExtension( "shdrfunc" )],
			new() { EnableCloud = false, EnableMounts = false } );
		picker.Title = "Open Shader Graph or Function";
		picker.OnAssetPicked = assets =>
		{
			if ( !closing && assets is [{ HasSourceFile: true } asset] )
				_ = OpenGraph( asset.GetSourceFile( true ) );
		};
		picker.ShowFor( this );
		picker.SetSelection( (Asset)null );
	}

	// Scan before this window writes its own checkpoints. Opening the menu never touches disk.
	private Task<FileInfo[]> recoveryFiles = GraphRecovery.FindCopies();

	private void RecoveryMenu( UI.Menu menu )
	{
		menu.Clear();
		if ( !recoveryFiles.IsCompletedSuccessfully || recoveryFiles.Result.Length == 0 )
		{
			menu.AddOption( recoveryFiles.IsFaulted ? "Could not read recovery files" :
				recoveryFiles.IsCompleted ? "No unsaved graphs" : "Looking for recovery files..." ).Enabled = false;
			return;
		}

		var copies = recoveryFiles.Result;
		foreach ( var file in copies )
		{
			var title = $"{GraphRecovery.Name( file.Name )}  ({file.LastWriteTime:g})";
			menu.AddOption( title, () => _ = OpenGraph( file.FullName ) ).Tooltip = "Open a local copy. Use Save As to keep it in Assets.";
		}

		menu.AddSeparator();
		menu.AddOption( "Clear Unsaved Graphs...", "delete_sweep", () => ConfirmClearRecovery( copies ) );
	}

	private void ConfirmClearRecovery( FileInfo[] copies )
	{
		var popup = new GraphPopup( menu, 340 );
		popup.Style.Padding = 14;
		popup.Add.Label( copies.Length == 1 ? "Permanently delete this recovery copy?" : $"Permanently delete all {copies.Length} recovery copies?" );
		var actions = popup.Add.Panel();
		actions.Style.MarginTop = 12;
		actions.Style.ColumnGap = 6;
		actions.Style.JustifyContent = Justify.FlexEnd;
		actions.AddChild( new UI.Button( "Cancel", null, "flatbutton", () => popup.Delete() ) );
		actions.AddChild( new UI.Button( "Clear", "delete", "primarybutton", async () =>
		{
			popup.Delete();
			recoveryFiles = GraphRecovery.ClearCopies( copies );
			var remaining = await recoveryFiles;
			if ( remaining.Length > 0 && IsValid && !closing )
				status.ShowMessage( "Some recovery copies could not be deleted. See the console for details.", 8 );
		} ) );
	}

	private async void PickFunction()
	{
		if ( Current is not {} page ) return;
		try
		{
			var asset = await PickOpenFile( "Shader functions|shdrfunc" );
			if ( page.IsOpen && !string.IsNullOrEmpty( asset ) ) await page.AddFunctionAsync( asset );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private Task<string> PickNewFile( string extension )
	{
		var folder = Directory.CreateDirectory( Path.Combine( Project.Current.GetAssetsPath(), "shaders" ) );
		var initial = Path.Combine( folder.FullName, "untitled" + extension );
		var type = extension == ".shdrfunc" ? "Shader function" : "Shader graph";
		return window.PickSaveFile( initial, $"{type} (*{extension})|{extension[1..]}" );
	}

	private async void Create( string extension, Func<GraphDocument> create )
	{
		try
		{
			// The engine serializes shader builds. Start only the requested preview while the dialog is open.
			var document = create();
			if ( viewport.IsVisible ) _ = viewport.PrepareShader( document.Domain );
			var path = await PickNewFile( extension );
			if ( string.IsNullOrEmpty( path ) || closing ) return;
			var destination = ResolveDestination( path, extension );
			var expected = await GraphAssets.DestinationRevision( destination );
			if ( closing ) return;
			CheckDestination( destination );
			await GraphAssets.CreateAsync( destination, document, expected );
			if ( closing ) return;
			CloseDestination( destination );
			await OpenGraph( destination );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private async void CreateMaterial()
	{
		if ( Current is not {} page || !page.Document.CanCreateMaterial ) return;
		try
		{
			var destination = await window.PickSaveFile( Path.ChangeExtension( page.FilePath, ".vmat" ), "Material|vmat" );
			if ( closing || !page.IsOpen || string.IsNullOrWhiteSpace( destination ) ) return;
			if ( !destination.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) ) destination += ".vmat";
			if ( await SavePage( page ) is not {} path ) return;
			var file = await GraphAssets.CreateMaterial( path, destination );
			if ( !closing ) status.ShowMessage( $"Created {Path.GetFileName( file )}", 3 );
		}
		catch ( Exception e ) { if ( !closing ) Report( e ); }
	}

	private async void Save( bool saveAs = false )
	{
		if ( Current is not {} page ) return;
		try
		{
			if ( await SavePage( page, saveAs ) is {} path )
				status.ShowMessage( $"Saved {Path.GetFileName( path )}", 2 );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private async void FindUsages()
	{
		if ( Current is not { IsFunction: true } page ) return;
		try
		{
			var file = page.FilePath;
			var uses = await System.Threading.Tasks.Task.Run( () => GraphAssets.FindUsages( file ) );
			if ( closing || Current != page ) return;
			var root = Project.Current.GetAssetsPath();
			_ = new GraphSearch( new GraphPopup( findButton, 360, alignRight: true ), "Find function usages",
				(query, parameters) => uses.Where( path => Path.GetRelativePath( root, path ).Contains( query, StringComparison.OrdinalIgnoreCase ) )
					.Select( path => new GraphSearch.Result( Path.GetFileName( path ), "account_tree", Path.GetRelativePath( root, path ), path, () => _ = OpenGraph( path ) ) ),
				emptyMessage: "No saved graphs use this function" );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private void FindTab()
	{
		if ( documents.Count < 2 ) return;

		var entries = tabs.Tabs.Select( tab =>
		{
			var path = documents[tab].FilePath;
			var folder = Path.GetFileName( Path.GetDirectoryName( path ) );
			return new GraphSearch.Result( tab.Text, tab == tabs.SelectedTab ? "check" : tab.Icon, folder, path,
				() => { if ( tab.Parent == tabs ) tabs.SelectTab( tab ); } );
		} ).ToArray();

		_ = new GraphSearch( new GraphPopup( tabList, 348, alignRight: true ), "Find an open tab",
			(query, _) => entries.Where( item => item.Help.Contains( query, StringComparison.OrdinalIgnoreCase ) ),
			emptyMessage: "No matching tabs" );
	}

	private void Cycle( int delta )
	{
		var headers = tabs.Tabs;
		if ( headers.Count < 2 || tabs.SelectedTab == null ) return;
		tabs.SelectTab( headers[(tabs.SelectedTab.SiblingIndex + delta + headers.Count) % headers.Count] );
	}

	// The native picker confirms replacement only for the exact name it returns.
	private static string ResolveDestination( string path, string extension )
	{
		var append = !Path.HasExtension( path );
		var destination = GraphAssets.Resolve( append ? path + extension : path, projectOnly: false );
		if ( !destination.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) ) throw new ArgumentException( $"Choose a {extension} file." );
		if ( append && File.Exists( destination ) ) throw new IOException( $"Select '{Path.GetFileName( destination )}' to confirm replacement." );
		return destination;
	}

	internal static GraphPage CheckDestination( string path, bool published = false )
	{
		var page = FindOpenGraph( path );
		page?.Inspector.PendingText?.Commit();
		if ( page?.Dirty == true )
			throw new IOException( published
				? $"The file was saved, but '{page.Title}' was edited during the save. Its tab is still open."
				: $"Save or discard changes to '{page.Title}' before replacing it." );
		return page;
	}

	// Keep the tab and its history until publication succeeds. The user can still edit during the write.
	internal void CloseDestination( string path )
	{
		if ( CheckDestination( path, published: true ) is not {} page ) return;
		tabs.RemoveTab( documents.First( x => x.Value == page ).Key );
	}

	// All save commands, including closing a dirty tab, need a real destination for a recovered graph.
	private async Task<string> SavePage( GraphPage page, bool saveAs = false )
	{
		page.Inspector.PendingText?.Commit();
		var path = page.FilePath;
		var recovered = page.IsRecovered;
		if ( !saveAs && !recovered ) return await page.SaveAsync() == null ? null : path;

		var extension = Path.GetExtension( path );
		var initial = recovered ? Path.Combine( Project.Current.GetAssetsPath(), GraphRecovery.Name( path ) + extension ) : path;
		var destination = await window.PickSaveFile( initial, $"Shader graph|{extension[1..]}" );
		if ( !page.IsOpen || string.IsNullOrEmpty( destination ) ) return null;
		destination = ResolveDestination( destination, extension );
		if ( string.Equals( path, destination, StringComparison.OrdinalIgnoreCase ) )
			return await page.SaveAsync() == null ? null : path;

		var expected = await GraphAssets.DestinationRevision( destination );
		if ( !page.IsOpen || page.FilePath != path ) return null;
		if ( !await page.SaveAsAsync( destination, expected ) ) return null;
		if ( recovered )
		{
			RememberFile( destination );
			if ( Current == page ) UpdateWindowTitle();
		}
		else if ( Current == page ) await OpenGraph( destination );
		return destination;
	}

	private async void SaveAll()
	{
		Current?.Inspector.PendingText?.Commit();
		try
		{
			if ( await SavePages( documents.Values ) && !closing ) status.ShowMessage( "Saved all open graphs.", 2 );
		}
		catch ( Exception e ) { Report( e ); }
	}

	// Generate each caller from its published dependencies, even when only a function changed.
	private async Task<bool> SavePages( IEnumerable<GraphPage> pages )
	{
		var pending = pages.ToDictionary( p => p, p => p.CurrentRevision );
		var functions = pending.Keys.Where( p => p.IsFunction ).ToDictionary( p => p.FilePath, StringComparer.OrdinalIgnoreCase );
		var calls = functions.ToDictionary( pair => pair.Key, pair => FunctionGraph.Calls( pair.Value.Document.NodeModels ).ToArray(), functions.Comparer );
		var order = await System.Threading.Tasks.Task.Run( () => GraphAssets.FunctionSaveOrder( calls ) );
		foreach ( var page in order.Select( path => functions[path] ).Concat( pending.Keys.Where( p => !p.IsFunction ) ) )
		{
			if ( !page.IsOpen || closing ) return false;
			if ( page.CurrentRevision != pending[page] || page.PendingEdit != null )
				throw new IOException( $"{page.Title} changed during Save All. Review your changes and save again." );
			if ( await SavePage( page ) == null ) return false;
		}
		if ( pending.Keys.Any( p => p.IsOpen && p.Dirty ) )
			throw new IOException( "Some graphs changed while saving. Save again to include the latest edits." );
		return true;
	}

	private async void OpenShader()
	{
		if ( Current is not { IsFunction: false } page ) return;
		try
		{
			if ( await SavePage( page ) is {} path ) EditorUtility.OpenFile( Path.ChangeExtension( path, ".shader" ) );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private async void CopyShader()
	{
		if ( Current is not { IsFunction: false } page ) return;
		try
		{
			var source = await page.GenerateShaderSource();
			if ( closing || Current != page ) return;
			UI.Clipboard.SetText( source );
			status.ShowMessage( "Copied shader source.", 2 );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private async void ExtractFunction()
	{
		if ( Current is not {} page || !page.Document.CanExtract( page.Selection ) )
		{
			status.ShowMessage( "Select nodes to extract into a function." );
			return;
		}
		try
		{
			var path = await PickNewFile( ".shdrfunc" );
			if ( page.IsOpen && !string.IsNullOrEmpty( path ) )
				await page.ExtractAsync( ResolveDestination( path, ".shdrfunc" ) );
		}
		catch ( Exception e ) { Report( e ); }
	}

	private void CloseTab()
	{
		if ( tabs.SelectedTab is {} tab ) tabs.CloseTab( tab );
	}

	private bool CanClose( UI.Tab tab ) => ConfirmClose( tab, false );

	private bool ConfirmClose( UI.Tab tab, bool closeWindow )
	{
		if ( !documents.TryGetValue( tab, out var page ) ) return true;
		page.Inspector.PendingText?.Commit();
		if ( !page.Dirty ) return true;
		if ( confirmation is { IsValid: true, IsDeleting: false } ) return false;

		var popup = new GraphPopup( tab, 340 );
		confirmation = popup;
		popup.Style.Padding = 14;
		popup.Add.Label( $"Save changes to {page.Title}?" );
		var actions = popup.Add.Panel();
		actions.Style.MarginTop = 12;
		actions.Style.ColumnGap = 6;
		var discard = actions.AddChild( new UI.Button( "Discard", null, "flatbutton", Finish ) );
		actions.Add.Panel().Style.FlexGrow = 1;
		actions.AddChild( new UI.Button( "Cancel", null, "flatbutton", () => popup.Delete() ) );
		UI.Button save = null;
		save = actions.AddChild( new UI.Button( page.IsRecovered ? "Save As..." : "Save", "save", "primarybutton", SaveAndClose ) );
		return false;

		async void SaveAndClose()
		{
			if ( save.Disabled ) return;
			save.Disabled = discard.Disabled = true;
			try
			{
				if ( await SavePage( page ) != null && !page.Dirty ) Finish();
			}
			catch ( Exception e ) { Report( e ); }
			finally
			{
				if ( popup.IsValid && !popup.IsDeleting ) save.Disabled = discard.Disabled = false;
			}
		}

		void Finish()
		{
			if ( !popup.IsValid || popup.IsDeleting || !page.IsOpen ) return;
			popup.Delete();
			confirmation = null;
			tabs.RemoveTab( tab );
			if ( closeWindow && !closing ) window.RequestClose();
		}
	}

	private bool CanCloseWindow()
	{
		Current?.Inspector.PendingText?.Commit();
		foreach ( var (tab, page) in documents )
		{
			if ( !page.Dirty ) continue;
			tabs.SelectTab( tab );
			return ConfirmClose( tab, true );
		}
		EditorCookie.Set( LayoutKey, desktop.State );
		EditorCookie.Set( "ShaderGraph.PanelSize", window.Size );
		closing = true;
		return true;
	}

	private static readonly string[] defaultNodes = ["Float", "Float2", "Float3", "Float4", "Color", "TextureSampler", "Multiply", "Add", "Lerp"];
	private static string ShortcutKey( int slot ) => $"ShaderGraph.QuickAdd.{slot + 1}";
	private static NodeDefinition ShortcutNode( int slot ) => NodeCatalog.Find( EditorCookie.Get( ShortcutKey( slot ), defaultNodes[slot] ) );

	private void NodeShortcuts( UI.Menu menu, NodeDefinition assign = null )
	{
		for ( int i = 0; i < defaultNodes.Length; i++ )
		{
			var slot = i;
			var node = ShortcutNode( slot );
			var option = menu.AddOption( node?.DisplayName ?? "Unassigned", node?.Icon, () =>
			{
				if ( assign == null ) Current?.QuickAdd( node );
				else EditorCookie.Set( ShortcutKey( slot ), assign.Name );
			} );
			option.Shortcut = (slot + 1).ToString();
			option.Enabled = assign != null || (Current != null && node is { CanCreate: true } && node.Supports( Current.Document.Domain ));
		}
		menu.AddSeparator();
		menu.AddOption( "Reset Shortcuts", "restart_alt", () =>
		{
			for ( int i = 0; i < defaultNodes.Length; i++ ) EditorCookie.Set( ShortcutKey( i ), defaultNodes[i] );
		} );
	}

	// Text entries consume their own undo/redo, but also mark forwarded keys such as Ctrl+S as handled.
	private bool TryDocumentShortcut( ButtonEvent e )
	{
		switch ( e.Button )
		{
			case "s": Save( e.HasShift ); break;
			case "p": FindTab(); break;
			case "tab": Cycle( e.HasShift ? -1 : 1 ); break;
			case "o": PickGraph(); break;
			case "n": NewSurface(); break;
			case "w": CloseTab(); break;
			case "z" when !e.StopPropagation: Current?.Replay( e.HasShift ); break;
			case "y" when !e.StopPropagation: Current?.Replay( true ); break;
			default: return false;
		}

		return true;
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.HasCtrl && TryDocumentShortcut( e ) )
		{
			e.StopPropagation = true;
			return;
		}

		if ( e.StopPropagation || properties.HasFocus ) return;
		if ( e.HasCtrl )
		{
			switch ( e.Button )
			{
				case "g": Current?.ChangeSelection( e.HasShift ? "Ungroup" : "Group" ); break;
				case "d": Current?.ChangeSelection( "Duplicate" ); break;
				case "a": Current?.SelectAll(); break;
				case "f": Find(); break;
				case "m" when e.HasShift: ShowProblems(); break;
				default: base.OnButtonTyped( e ); return;
			}
		}
		else if ( e.HasAlt && e.Button == "p" ) Current?.RemoveFromComment();
		else if ( e.HasAlt && e.Button == "up" ) Current?.Leave();
		else if ( e.HasAlt && e.Button == "down" ) Current?.EnterSelection();
		else if ( e.Button == "x" && e.HasShift && !e.HasAlt ) Current?.ChangeSelection( "Dissolve" );
		else if ( e.Button == "delete" ) Current?.ChangeSelection( "Delete" );
		else if ( e.Button == "m" ) Current?.ToggleMute();
		else if ( e.Button == "f2" ) Rename();
		else if ( e.Button == "f" ) Current?.Frame();
		else if ( e.Button == "a" && e.HasShift ) Current?.AddNode();
		else if ( e.Button == "c" && e.HasShift ) Current?.CommentSelection();
		else if ( !e.HasAlt && !e.HasShift && e.Button is [>= '1' and <= '9'] && Current != null )
			Current.QuickAdd( ShortcutNode( e.Button[0] - '1' ) );
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}

	private const string RecentFilesKey = "ShaderGraph.RecentFiles";
	private static List<string> RecentFiles => ReadSavedList( ProjectCookie, RecentFilesKey );

	// A stored JSON null is valid to the cookie reader, even with a fallback.
	internal static List<string> ReadSavedList( CookieContainer cookies, string key )
	{
		var items = cookies.Get<List<string>>( key, null ) ?? [];
		items.RemoveAll( string.IsNullOrWhiteSpace );
		return items;
	}

	private static void RememberFile( string path )
	{
		var entry = Path.GetRelativePath( Project.Current.GetAssetsPath(), path ).Replace( '\\', '/' );
		var recent = RecentFiles;
		if ( recent.Count > 0 && recent[0] == entry ) return;
		recent.RemoveAll( p => string.Equals( p, entry, StringComparison.OrdinalIgnoreCase ) );
		recent.Insert( 0, entry );
		if ( recent.Count > 10 ) recent.RemoveRange( 10, recent.Count - 10 );
		ProjectCookie.Set( RecentFilesKey, recent );
	}
}
