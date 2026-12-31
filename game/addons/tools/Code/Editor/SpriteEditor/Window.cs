using Sandbox.Helpers;
using System.IO;
using System.Text.Json.Nodes;
using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

[EditorApp( "Sprite Editor", "emoji_emotions", "Edit 2D sprites" )]
public sealed partial class Window : PanelAssetEditor
{
	private readonly UndoSystem history = new();
	private readonly Preview preview;
	private readonly AnimationList animations;
	private readonly Inspector inspector;
	private readonly Timeline timeline;
	private readonly UI.Button undo, redo;
	private Asset asset;
	private JsonObject state, saved;
	private string mergeKey;
	private RealTimeSince edited;
	private AssetDialog confirmation;
	private bool pickingFile;

	internal Sprite Sprite { get; private set; } = new();
	internal Sprite.Animation Animation { get; private set; }
	internal bool Playing { get; private set; } = true;
	internal int Filter { get; private set; }
	internal int Frame
	{
		get => preview.Renderer.CurrentFrameIndex;
		set => preview.Renderer.CurrentFrameIndex = Math.Clamp( value, 0, Math.Max( 0, FrameCount - 1 ) );
	}
	internal int FrameCount => Animation?.Frames?.Count ?? 0;
	private bool Dirty => state != saved;

	public override bool CanOpenMultipleAssets => true;

	public static void Open()
	{
		if ( IAssetEditor.OpenMultiAssetEditors.GetValueOrDefault( "sprite" ) is Window { IsValid: true } existing )
			existing.Host.Focus();
		else
			new Window().ShowEditor();
	}

	[EditorForAssetType( "sprite" )]
	public static void OpenAsset( Asset asset )
	{
		var window = new Window();
		window.AssetOpen( asset );
		window.ShowEditor();
	}

	private Window() : base( "Sprite Editor", "emoji_emotions", new( 1280, 760 ) )
	{
		Host.MinSize = new( 940, 600 );
		Filter = EditorCookie.Get( "SpriteEditor.Antialiasing", 2 );
		var file = Menus.AddMenu( "File" );
		file.AddOption( "New...", "note_add", New ).Shortcut = "Ctrl+N";
		file.AddOption( "Open...", "folder_open", PickSprite ).Shortcut = "Ctrl+O";
		file.AddOption( "Save", "save", () => _ = Save() ).Shortcut = "Ctrl+S";
		file.AddOption( "Save As...", "save_as", () => _ = Save( true ) ).Shortcut = "Ctrl+Shift+S";
		file.AddSeparator();
		file.AddOption( "Close Window", "close", Host.RequestClose ).Shortcut = "Ctrl+Q";

		Tools.AddButton( "", "note_add", New ).Tooltip = "New sprite (Ctrl+N)";
		Tools.AddButton( "", "folder_open", PickSprite ).Tooltip = "Open sprite (Ctrl+O)";
		Tools.AddButton( "", "save", () => _ = Save() ).Tooltip = "Save sprite (Ctrl+S)";
		Tools.AddSeparator();
		undo = Tools.AddButton( "", "undo", () => history.Undo() );
		redo = Tools.AddButton( "", "redo", () => history.Redo() );
		var edit = Menus.AddMenu( "Edit" );
		var undoItem = edit.AddOption( "Undo", "undo", () => history.Undo() );
		var redoItem = edit.AddOption( "Redo", "redo", () => history.Redo() );
		undoItem.Shortcut = "Ctrl+Z";
		redoItem.Shortcut = "Ctrl+Y";
		edit.AboutToShow += _ =>
		{
			undoItem.Enabled = history.Back.Count > 0;
			redoItem.Enabled = history.Forward.Count > 0;
		};
		history.OnUndo += _ => UpdateCommands();
		history.OnRedo += _ => UpdateCommands();

		preview = new Preview( this );
		inspector = new Inspector( this );
		animations = new AnimationList( this );
		timeline = new Timeline( this );
		AddDock( "Preview", "emoji_emotions", preview );
		AddDock( "Inspector", "edit", inspector, DockPosition.Left, 0.31f );
		AddDock( "Animations", "directions_walk", animations, DockPosition.Bottom, 0.42f, "Inspector" );
		AddDock( "Timeline", "view_column", timeline, DockPosition.Bottom, 0.36f, "Preview" );
		Status.AddLeft( new UI.Label( "Space to play or pause. Double-click a frame to edit it. Drag the blue handles to set the loop." ) );
		ResetHistory();
		IAssetEditor.OpenMultiAssetEditors["sprite"] = this;
	}

	public override void OnDeleted()
	{
		if ( IAssetEditor.OpenMultiAssetEditors.GetValueOrDefault( "sprite" ) == this )
			IAssetEditor.OpenMultiAssetEditors.Remove( "sprite" );
		base.OnDeleted();
	}

	protected override void ExtendViewMenu( UI.Menu menu )
	{
		var filters = menu.AddMenu( "Texture Filtering", "texture" );
		string[] names = ["Point", "Bilinear", "Trilinear", "Anisotropic"];
		for ( int i = 0; i < names.Length; i++ )
		{
			int value = i;
			filters.AddOption( names[i], () =>
			{
				Filter = value;
				EditorCookie.Set( "SpriteEditor.Antialiasing", Filter );
			} ).Checked = Filter == i;
		}
		menu.AddSeparator();
	}

	public override void AssetOpen( Asset next )
	{
		Host.Focus();
		if ( next == asset ) return;
		ConfirmChanges( () =>
		{
			if ( next?.LoadResource<Sprite>() is not { } loaded )
			{
				Status.ShowMessage( "Could not load this sprite." );
				return;
			}
			asset = next;
			TrackAsset( next );
			Sprite = loaded;
			ResetHistory();
		} );
	}

	private async void New()
	{
		if ( await PickPath( true ) is not { } path ) return;
		if ( File.Exists( path ) ) { Status.ShowMessage( "Choose a new filename." ); return; }
		ConfirmChanges( () =>
		{
			if ( AssetSystem.CreateResource( "sprite", path ) is { } created ) AssetOpen( created );
		} );
	}

	private async void PickSprite()
	{
		if ( await PickPath( false ) is not { } path ) return;
		var next = AssetSystem.FindByPath( path );
		if ( next != null ) AssetOpen( next );
		else Status.ShowMessage( "Choose a sprite in a mounted asset folder." );
	}

	private async Task<string> PickPath( bool save )
	{
		if ( pickingFile ) return null;
		pickingFile = true;
		try
		{
			var root = Project.Current.GetAssetsPath();
			const string filter = "Sprites (*.sprite)|sprite";
			var path = save ? await Host.PickSaveFile( Path.Combine( root, "untitled.sprite" ), filter ) : await Host.PickOpenFile( root, filter );
			if ( !IsValid || string.IsNullOrEmpty( path ) ) return null;
			if ( !Path.HasExtension( path ) ) path += ".sprite";
			if ( path.EndsWith( ".sprite", StringComparison.OrdinalIgnoreCase ) ) return path;
			Status.ShowMessage( "Choose a .sprite file." );
			return null;
		}
		finally { pickingFile = false; }
	}

	private async Task<bool> Save( bool saveAs = false )
	{
		var destination = asset;
		if ( saveAs || destination == null )
		{
			if ( await PickPath( true ) is not { } path ) return false;
			destination = AssetSystem.CreateResource( "sprite", path );
		}

		var copy = Sprite;
		if ( destination != asset )
		{
			copy = new Sprite();
			copy.Deserialize( Sprite.Serialize() );
		}
		if ( destination == null || !destination.SaveToDisk( copy ) )
		{
			Status.ShowMessage( "Could not save the sprite." );
			return false;
		}
		if ( destination != asset )
		{
			int index = Sprite.Animations.IndexOf( Animation );
			Sprite.Deserialize( saved );
			Sprite = copy;
			asset = destination;
			TrackAsset( asset );
			Select( Sprite.Animations.ElementAtOrDefault( index ) );
		}
		saved = state;
		mergeKey = null;
		UpdateCommands();
		return true;
	}

	protected override bool CanClose()
	{
		if ( pickingFile ) return false;
		if ( !Dirty ) return true;
		ConfirmChanges( Host.Dispose );
		return false;
	}

	private void ConfirmChanges( Action next )
	{
		if ( !Dirty ) { next(); return; }
		if ( confirmation.IsValid() ) return;
		confirmation = new AssetDialog( this, "Unsaved Changes", "Save changes to this sprite before continuing?" );
		confirmation.Choice( "Cancel" );
		confirmation.Choice( "Discard", () =>
		{
			Sprite.Deserialize( saved );
			ResetHistory();
			next();
		} );
		confirmation.Choice( "Save", async () => { if ( await Save() ) next(); }, true );
	}

	private void ResetHistory()
	{
		history.Initialize();
		saved = state = Sprite.Serialize();
		Select( Sprite.Animations.FirstOrDefault() );
		UpdateCommands();
	}

	internal void Select( Sprite.Animation animation )
	{
		Animation = animation;
		mergeKey = null;
		animations.Refresh();
		inspector.Bind();
		preview.Refresh();
		timeline.Refresh();
	}

	internal void Edit( string name, Action edit, Sprite.Animation select = null )
	{
		int previous = Sprite.Animations.IndexOf( Animation );
		edit();
		Select( select ?? (Sprite.Animations.Contains( Animation ) ? Animation : Sprite.Animations.FirstOrDefault()) );
		Record( name, previousIndex: previous );
	}

	// Keep one history entry for a continuous property drag. Snapshots are shared between adjacent edits.
	internal void Record( string name, bool continuous = false, int? previousIndex = null )
	{
		var before = state;
		var after = Sprite.Serialize();
		if ( JsonNode.DeepEquals( before, after ) ) return;
		state = after;
		var index = Sprite.Animations.IndexOf( Animation );
		void Apply( JsonObject snapshot, int selected )
		{
			Sprite.Deserialize( snapshot );
			state = snapshot;
			Select( Sprite.Animations.ElementAtOrDefault( selected ) ?? Sprite.Animations.FirstOrDefault() );
			UpdateCommands();
		}
		if ( continuous && mergeKey == name && edited < 0.5f && history.Back.TryPeek( out var last ) )
			last.Redo = () => Apply( after, index );
		else
			history.Insert( name, () => Apply( before, previousIndex ?? index ), () => Apply( after, index ) );
		mergeKey = continuous ? name : null;
		edited = 0;
		UpdateCommands();
	}

	private void UpdateCommands()
	{
		Host.Title = $"{asset?.Name ?? "Untitled"}{(Dirty ? " *" : "")} - Sprite Editor";
		undo.Disabled = !history.Back.TryPeek( out var back );
		redo.Disabled = !history.Forward.TryPeek( out var forward );
		undo.Tooltip = $"Undo {back?.Name} (Ctrl+Z)";
		redo.Tooltip = $"Redo {forward?.Name} (Ctrl+Y)";
	}

	internal void ShowError( string message ) => Status.ShowMessage( message );

	internal void TogglePlay()
	{
		if ( FrameCount == 0 ) return;
		if ( !Playing && Animation.LoopMode == Sprite.LoopMode.None && Frame == FrameCount - 1 ) Frame = 0;
		Playing = !Playing;
		preview.Renderer.PlaybackSpeed = Playing ? 1 : 0;
		timeline.UpdatePlay();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.StopPropagation ) return;
		if ( e.HasCtrl )
		{
			switch ( e.Button )
			{
				case "n": New(); break;
				case "o": PickSprite(); break;
				case "s": _ = Save( e.HasShift ); break;
				case "q": Host.RequestClose(); break;
				case "z": history.Undo(); break;
				case "y": history.Redo(); break;
				case "d": timeline.Duplicate(); break;
				default: base.OnButtonTyped( e ); return;
			}
		}
		else if ( e.Button == "space" ) TogglePlay();
		else if ( e.Button == "delete" ) timeline.DeleteSelection();
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}
}
