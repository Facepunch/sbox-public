using Sandbox.Helpers;
using System.IO;
using UI = Sandbox.UI;

namespace Editor.RectEditor;

[EditorApp( "Hotspot Editor", "dashboard", "Define hotspot materials" )]
public sealed class HotspotEditorWindow : Window, AssetSystem.IEventListener
{
	private HotspotEditorWindow() : base( false ) { }

	public static void Open() => new HotspotEditorWindow().ShowEditor();

	[EditorForAssetType( "rect" )]
	public static void OpenAsset( Asset asset )
	{
		var window = new HotspotEditorWindow();
		window.AssetOpen( asset );
		window.ShowEditor();
	}

	// Materials can finish compiling after the layout opens.
	void AssetSystem.IEventListener.OnAssetChanged( Asset material )
	{
		if ( Asset is null || material.AssetType != AssetType.Material ) return;

		var references = !material.IsDeleted && ReferencesLayout( material );
		if ( references == MaterialReferences.Contains( material ) ) return;

		MaterialReferences = references ? [.. MaterialReferences, material] : [.. MaterialReferences.Where( x => x != material )];

		var selected = AssetSystem.FindByPath( Settings.ReferenceMaterial );
		MaterialReference.SetReferences( MaterialReferences, !references && selected == material ? null : selected );
	}
}

public abstract class Window : PanelAssetEditor
{
	public Document Document { get; private set; } = new();
	public Settings Settings { get; private set; } = new();
	public bool GridEnabled { get; private set; } = true;
	protected Asset Asset;
	protected Asset[] MaterialReferences = [];
	protected readonly RectView RectView;
	protected readonly MaterialReference MaterialReference;
	private readonly Properties properties;
	private readonly UndoSystem history = new();
	private readonly UI.Button grid, normalized, undo, redo, smaller, bigger;
	private readonly UI.Label gridSize;
	private AssetDialog confirmation;
	private bool pickingFile;

	protected Window( bool fast ) : base( fast ? "Fast Texturing Tool" : "Hotspot Editor", "dashboard", new( 1100, 760 ) )
	{
		Host.MinSize = new( 860, 580 );
		Settings.IsFastTextureTool = fast;
		Document.OnModified = OnDocumentModified;
		history.Initialize();
		RectView = new RectView( this );
		if ( !fast )
		{
			BuildFileMenu();
			properties = new Properties();
			MaterialReference = new MaterialReference( Host, OnReferenceChanged );
			MaterialReference.SetReferences( [] );
			AddDock( "Rect View", "space_dashboard", RectView );
			AddDock( "Properties", "edit", properties, DockPosition.Left, 0.32f );
			AddDock( "Material Reference", "texture", MaterialReference, DockPosition.Bottom, 0.4f, "Properties" );
			Tools.AddButton( "", "note_add", New ).Tooltip = "New layout (Ctrl+N)";
			Tools.AddButton( "", "folder_open", PickLayout ).Tooltip = "Open layout (Ctrl+O)";
			Tools.AddButton( "", "save", () => _ = Save() ).Tooltip = "Save layout (Ctrl+S)";
			Tools.AddSeparator();
			Status.AddLeft( new UI.Label( "Drag to draw. Shift-click to extend selection. Middle-drag to pan. Scroll to zoom." ) );
		}

		undo = Tools.AddButton( "", "undo", () => history.Undo() );
		redo = Tools.AddButton( "", "redo", () => history.Redo() );
		undo.Tooltip = "Undo (Ctrl+Z)";
		redo.Tooltip = "Redo (Ctrl+Y)";
		Tools.AddSeparator();
		grid = Tools.AddToggle( "", "grid_on", GridEnabled, SetGridEnabled );
		grid.Tooltip = "Toggle grid snapping (Ctrl+G). Hold Ctrl while dragging to bypass it.";
		smaller = Tools.AddButton( "", "remove", SmallerGrid );
		smaller.Tooltip = "Decrease grid size ([)";
		gridSize = Tools.AddChild( new UI.Label() );
		bigger = Tools.AddButton( "", "add", BiggerGrid );
		bigger.Tooltip = "Increase grid size (])";
		Tools.AddSeparator();
		if ( !fast )
		{
			normalized = Tools.AddToggle( "Normalized", "photo_size_select_small", false, SetNormalizedValues );
			normalized.Tooltip = "Edit UV bounds instead of pixel position and size";
			Tools.AddSpacer();
			Tools.AddButton( "", "fit_screen", RectView.FitView ).Tooltip = "Fit texture to view (F)";
			UpdateProperties();
		}
	}

	private void BuildFileMenu()
	{
		var file = Menus.AddMenu( "File" );
		file.AddOption( "New", "note_add", New ).Shortcut = "Ctrl+N";
		file.AddOption( "Open...", "folder_open", PickLayout ).Shortcut = "Ctrl+O";
		file.AddOption( "Save", "save", () => _ = Save() ).Shortcut = "Ctrl+S";
		file.AddSeparator();
		file.AddOption( "Close Window", "close", Host.RequestClose ).Shortcut = "Ctrl+Q";
		var edit = Menus.AddMenu( "Edit" );
		edit.AboutToShow += menu =>
		{
			menu.Clear();
			menu.AddOption( "Undo", "undo", () => history.Undo() ).Enabled = history.Back.Count > 0;
			menu.AddOption( "Redo", "redo", () => history.Redo() ).Enabled = history.Forward.Count > 0;
			menu.AddSeparator();
			menu.AddOption( "Select All", "select_all", SelectAll ).Shortcut = "Ctrl+A";
			menu.AddOption( "Clear Selection", "deselect", ClearSelection ).Enabled = Document.SelectedRectangles.Count > 0;
			menu.AddOption( "Delete Selected", "delete", DeleteSelected ).Enabled = Document.SelectedRectangles.Any( x => x.CanDelete );
		};
	}

	public override void Tick()
	{
		base.Tick();
		undo.Disabled = history.Back.Count == 0;
		redo.Disabled = history.Forward.Count == 0;
		bool fast = Settings.IsFastTextureTool;
		float spacing = fast ? EditorScene.GizmoSettings.GridSpacing : Settings.GridSize;
		smaller.Disabled = spacing <= (fast ? 0.125f : 1);
		bigger.Disabled = spacing >= (fast ? 128 : GridLimit);
		if ( spacing != lastSpacing )
		{
			gridSize.Text = spacing.ToString( "0.###" );
			lastSpacing = spacing;
		}
	}

	private float lastSpacing;
	private int GridLimit => Math.Min( RectAssetData.Resolution, (int)MathF.Max( GetImageSize().x, GetImageSize().y ) );

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.StopPropagation ) return;
		bool fast = Settings.IsFastTextureTool;
		if ( e.HasCtrl && e.Button == "z" ) history.Undo();
		else if ( e.HasCtrl && e.Button == "y" ) history.Redo();
		else if ( e.HasCtrl && e.Button == "a" ) SelectAll();
		else if ( e.HasCtrl && e.Button == "q" ) Host.RequestClose();
		else if ( e.HasCtrl && e.Button == "g" ) SetGridEnabled( !GridEnabled );
		else if ( e.Button == "lbracket" ) SmallerGrid();
		else if ( e.Button == "rbracket" ) BiggerGrid();
		else if ( !fast && e.HasCtrl && e.Button == "n" ) New();
		else if ( !fast && e.HasCtrl && e.Button == "s" ) _ = Save();
		else if ( !fast && e.HasCtrl && e.Button == "o" ) PickLayout();
		else if ( !fast && e.Button == "f" ) RectView.FitView();
		else if ( !fast && e.Button == "escape" ) ClearSelection();
		else if ( !fast && e.Button == "delete" ) DeleteSelected();
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}

	public void ExecuteUndoableAction( string title, Action action )
	{
		var before = Document.Capture( Settings );
		action();
		RecordEdit( title, before );
	}

	internal void RecordEdit( string title, Action before )
	{
		history.Insert( title, before, Document.Capture( Settings ) );
	}

	private void DeleteSelected()
	{
		if ( !Document.SelectedRectangles.Any( x => x.CanDelete ) )
			return;

		ExecuteUndoableAction( "Delete Rectangles", () => Document.DeleteRectangles( Document.SelectedRectangles.ToArray() ) );
	}

	private void ClearSelection()
	{
		if ( !Document.SelectedRectangles.Any() )
			return;

		ExecuteUndoableAction( "Clear Selection", () => Document.ClearSelection() );
	}

	private void SelectAll()
	{
		ExecuteUndoableAction( "Select All", () => Document.SelectAll() );
	}

	private void SetNormalizedValues( bool enabled )
	{
		Settings.ShowNormalizedValues = enabled;
		UpdateProperties();
	}

	internal void SetGridEnabled( bool enabled )
	{
		GridEnabled = enabled;
		grid.Active = enabled;
	}

	internal void BiggerGrid()
	{
		if ( Settings.IsFastTextureTool )
		{
			EditorScene.GizmoSettings.GridSpacing = Math.Min( EditorScene.GizmoSettings.GridSpacing * 2, 128f );
		}
		else
		{
			var limit = GridLimit;
			if ( Settings.GridSize >= limit ) return;

			SetGridSize( Math.Min( Settings.GridSize * 2, limit ) );
		}
	}

	internal void SmallerGrid()
	{
		if ( Settings.IsFastTextureTool )
			EditorScene.GizmoSettings.GridSpacing = Math.Max( EditorScene.GizmoSettings.GridSpacing / 2, 0.125f );
		else
			SetGridSize( Math.Max( Settings.GridSize / 2, 1 ) );
	}

	private void SetGridSize( int size )
	{
		if ( size == Settings.GridSize ) return;
		ExecuteUndoableAction( "Change Grid Size", () =>
		{
			Settings.GridSize = size;
			Document.Modified = true;
			OnDocumentModified();
		} );
	}

	internal Vector2 GetImageSize() => RectView?.ImageSize ?? new Vector2( 512 );

	protected void OnDocumentModified()
	{
		if ( Settings.IsFastTextureTool ) { UpdateMeshFaces(); return; }
		Host.Title = $"{Asset?.Name ?? "Untitled"}{(Document.Modified ? " *" : "")} - Hotspot Editor";
		UpdateProperties();
	}

	protected virtual void UpdateMeshFaces() { }

	private void UpdateProperties() => properties.Bind( this );

	private void OnReferenceChanged( Asset asset )
	{
		var material = asset?.LoadResource<Material>();
		Settings.ReferenceMaterial = material?.ResourcePath;
		RectView.SetMaterial( material );
		MaterialReference.SetPreview( RectView.PreviewTexture );
	}

	// Use compiled dependencies to avoid reading every .vmat on disk.
	protected bool ReferencesLayout( Asset material ) => AssetSystem.FindByPath( RectAssetData.Definition( material, readSource: false ) ) == Asset;

	public override void AssetOpen( Asset asset )
	{
		var assetData = RectAssetData.Find( asset );
		if ( assetData is null )
		{
			Status.ShowMessage( $"Could not open hotspot layout {asset?.Path}." );
			return;
		}

		Asset = asset;
		TrackAsset( asset );
		Document = new Document( this, assetData, OnDocumentModified );
		Settings = assetData.Settings ?? new Settings();
		normalized.Active = Settings.ShowNormalizedValues;

		var previousMat = AssetSystem.FindByPath( Settings.ReferenceMaterial );
		MaterialReferences = AssetSystem.All.Where( x => x.AssetType == AssetType.Material && ReferencesLayout( x ) ).ToArray();
		MaterialReference.SetReferences( MaterialReferences, previousMat );
		RectView.ResetView();

		history.Initialize();
		OnDocumentModified();

		var skipped = Document.SkippedRectangles;
		Status.ShowMessage( skipped == 0 ? "" : $"Saving this layout will remove {skipped} invalid {(skipped == 1 ? "rectangle" : "rectangles")}.", 0 );
	}

	private void New() => ConfirmChanges( () =>
	{
		Settings = new Settings();
		normalized.Active = false;
		Status.ClearMessage();
		Document = new Document { OnModified = OnDocumentModified };
		Asset = null;
		TrackAsset( null );
		MaterialReferences = [];
		MaterialReference.SetReferences( null );
		RectView.ResetView();
		history.Initialize();
		OnDocumentModified();
	} );

	private async void PickLayout()
	{
		if ( pickingFile ) return;
		pickingFile = true;
		try
		{
			var path = await Host.PickOpenFile( Project.Current.GetAssetsPath(), "Hotspot layouts|rect" );
			if ( !IsValid || string.IsNullOrEmpty( path ) ) return;
			if ( AssetSystem.FindByPath( path ) is not { AssetType.FileExtension: "rect" } asset )
			{
				Status.ShowMessage( "Choose a layout in a mounted asset folder." );
				return;
			}
			if ( asset != Asset ) ConfirmChanges( () => AssetOpen( asset ) );
		}
		finally { pickingFile = false; }
	}

	protected override bool CanClose()
	{
		if ( pickingFile ) return false;
		if ( Settings.IsFastTextureTool || !Document.Modified ) return true;
		ConfirmChanges( Host.Dispose );
		return false;
	}

	private void ConfirmChanges( Action next )
	{
		if ( !Document.Modified ) { next(); return; }
		if ( confirmation.IsValid() ) return;
		confirmation = new AssetDialog( this, "Unsaved Changes", "Save this hotspot layout before continuing?" );
		confirmation.Choice( "Cancel" );
		confirmation.Choice( "Discard", next );
		confirmation.Choice( "Save", async () => { if ( await Save() ) next(); }, true );
	}

	private async Task<bool> Save()
	{
		if ( pickingFile ) return false;
		string savePath = null;
		if ( Asset == null )
		{
			pickingFile = true;
			try
			{
				savePath = await Host.PickSaveFile( Path.Combine( Project.Current.GetAssetsPath(), "untitled.rect" ), "Hotspot layouts|rect" );
				if ( !IsValid || string.IsNullOrWhiteSpace( savePath ) ) return false;
				if ( !Path.HasExtension( savePath ) ) savePath += ".rect";
				if ( !savePath.EndsWith( ".rect", StringComparison.OrdinalIgnoreCase ) )
				{
					Status.ShowMessage( "Choose a .rect file." );
					return false;
				}
			}
			finally { pickingFile = false; }
		}
		else if ( AssetSystem.IsCloudInstalled( Asset.Package ) )
		{
			Status.ShowMessage( "Installed cloud layouts are read-only." );
			return false;
		}

		var assetData = new RectAssetData
		{
			RectangleSets = Document.SetNames.Select( name => new RectAssetData.SubrectSet { Name = name, Rectangles = [] } ).ToList(),
			Settings = Settings
		};

		static int Encode( float value ) => (int)MathF.Round( value * RectAssetData.Resolution );
		foreach ( var rectangle in Document.Rectangles )
		{
			var rect = new RectAssetData.Subrect
			{
				Min = [Encode( rectangle.Min.x ), Encode( rectangle.Min.y )],
				Max = [Encode( rectangle.Max.x ), Encode( rectangle.Max.y )],
				Properties = new() { AllowRotation = rectangle.AllowRotation, AllowTiling = rectangle.AllowTiling }
			};
			if ( !rect.IsValid )
			{
				Document.SelectRectangle( rectangle, SelectionOperation.Set );
				Status.ShowMessage( "Cannot save. The selected rectangle must have a positive size and fit inside the texture." );
				return false;
			}

			assetData.RectangleSets[rectangle.SetIndex].Rectangles.Add( rect );
		}

		var path = Asset is null ? savePath : Asset.GetSourceFile( true );
		try
		{
			System.IO.File.WriteAllText( path, Json.Serialize( assetData ) );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			Status.ShowMessage( $"Could not save hotspot layout. {e.Message}" );
			return false;
		}

		Asset ??= AssetSystem.RegisterFile( savePath );

		if ( Asset == null ) { Status.ShowMessage( "Could not register the layout." ); return false; }
		TrackAsset( Asset );
		Status.ClearMessage();
		Document.Modified = false;
		OnDocumentModified();
		return true;
	}
}
