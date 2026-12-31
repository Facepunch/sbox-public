using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public abstract class AssetDocumentEditor : AnimationWindow, IAssetEditor, AssetSystem.IEventListener
{
	private UI.Label _error;
	private readonly UI.Button _save, _undo, _redo;
	private readonly string _name;
	protected Asset Asset { get; private set; }
	private protected AnimationDocumentSession Session { get; private set; }
	private protected abstract IAnimationDocument LoadDocument( string path );
	protected abstract void CreateEditor( Panel center, Panel settings );
	protected abstract void RefreshDocument();
	protected abstract void UpdatePreview();
	protected abstract void RefreshCompiledAsset();
	public bool CanOpenMultipleAssets => false;

	protected AssetDocumentEditor( string name, string icon ) : base( name, $"Animation{name}Editor.Panels", icon )
	{
		_name = name;
		var file = Menus.AddMenu( "File" );
		file.AddOption( "Save", "save", () => Save() ).Shortcut = "Ctrl+S";
		file.AddOption( "Revert Changes", "restore", Revert );
		file.AddSeparator();
		file.AddOption( "Close", "close", () => Host.RequestClose() ).Shortcut = "Ctrl+W";
		var edit = Menus.AddMenu( "Edit" );
		edit.AddOption( "Undo", "undo", Undo ).Shortcut = "Ctrl+Z";
		edit.AddOption( "Redo", "redo", Redo ).Shortcut = "Ctrl+Y";
		var bar = AddChild<UI.Toolbar>();
		_save = bar.AddButton( "Save", "save", () => Save() );
		_undo = bar.AddButton( "", "undo", Undo );
		_redo = bar.AddButton( "", "redo", Redo );
	}

	public void AssetOpen( Asset asset )
	{
		Asset = asset;
		Session = new AnimationDocumentSession( asset, LoadDocument );
		Session.Changed += OnDocumentChanged;
		EditorEvent.Register( this );
		IAssetEditor.OpenSingleEditors[asset.AbsolutePath ?? asset.Name] = this;
		BuildDocks();
		OnDocumentChanged();
	}

	protected override void RegisterDocks()
	{
		var center = Register( "Preview", "visibility", false );
		_error = center.Add.Label( "" );
		_error.Style.FontColor = GraphColors.Red;
		_error.Style.Margin = 8;
		var settings = Register( "Settings", "tune" );
		settings.Style.Overflow = OverflowMode.Scroll;
		settings.Style.Padding = 6;
		CreateEditor( center, settings );
	}

	protected override void ArrangeDocks()
	{
		Docks.Dock( "Preview" );
		Docks.Dock( "Settings", "Preview", DockPosition.Right, 0.32f );
	}

	protected void Commit( string name ) => Session.Commit( name );
	protected void OnPreviewModelChanged() => Commit( "Set Preview Model" );
	protected virtual bool ValidateDocument() => true;

	protected void OnDocumentChanged( bool refresh = true )
	{
		if ( refresh ) RefreshDocument();
		_error.Style.Display = DisplayMode.None;
		_save.Disabled = Session.ReadOnly;
		_undo.Disabled = !Session.CanUndo;
		_redo.Disabled = !Session.CanRedo;
		Host.Title = $"{Asset.Name}{(Asset.HasUnsavedChanges ? " *" : "")} - {_name} Editor{(Session.ReadOnly ? " (Read Only)" : "")}";
		UpdatePreview();
	}

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset != Asset ) return;
		if ( !Session.Reload() ) RefreshCompiledAsset();
	}

	protected virtual void FinishEditing() => Focus();

	private bool Save()
	{
		FinishEditing();
		if ( Session.ReadOnly || !ValidateDocument() ) return false;
		if ( !Session.Save() ) return ShowError( "Couldn't save this animation asset. See the console for details." );
		Asset.Compile( false );
		return true;
	}

	protected bool ShowError( string message )
	{
		_error.Text = message;
		_error.Style.Display = DisplayMode.Flex;
		ShowDock( "Preview" );
		return false;
	}

	private void Undo()
	{
		FinishEditing();
		Session.Undo();
	}

	private void Redo()
	{
		FinishEditing();
		Session.Redo();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( !e.HasCtrl ) { base.OnButtonTyped( e ); return; }
		switch ( e.Button )
		{
			case "s": Save(); break;
			case "z" when !e.HasShift: Undo(); break;
			case "z": case "y": Redo(); break;
			case "w": Host.RequestClose(); break;
			default: base.OnButtonTyped( e ); return;
		}
		e.StopPropagation = true;
	}

	private void Revert()
	{
		FinishEditing();
		if ( Session.ReadOnly || !Asset.HasUnsavedChanges ) return;
		Prompt.Confirm( this, $"Discard changes to '{Asset.Name}'?", "Revert", Session.Reset );
	}

	protected override bool CanCloseWindow()
	{
		FinishEditing();
		if ( Session == null || !Asset.HasUnsavedChanges ) return true;
		return AskSave( _save, Asset.Name, () => System.Threading.Tasks.Task.FromResult( Save() ), () =>
		{
			if ( Asset.HasUnsavedChanges ) Session.Reset();
			Host.RequestClose();
		} );
	}

	public void SelectMember( string memberName ) { }

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		if ( Session != null )
		{
			var key = Asset.AbsolutePath ?? Asset.Name;
			if ( IAssetEditor.OpenSingleEditors.GetValueOrDefault( key ) == this )
				IAssetEditor.OpenSingleEditors.Remove( key );
			Session.Changed -= OnDocumentChanged;
		}
		base.OnDeleted();
	}
}
