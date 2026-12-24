using Sandbox.ModelDoc.Document;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor.ModelDoc;

internal sealed class ModelDocBoneMergeTool : Panel
{
	private const string Filter = "ModelDoc Prefab|vmdl_prefab";

	private readonly ModelDocPreview _preview;
	private readonly Panel _list;

	public ModelDocBoneMergeTool( ModelDocPreview preview )
	{
		_preview = preview;
		AddClass( "modeldoc-tool-page" );

		Add.Label( "Models bone merged onto the preview.", "modeldoc-tool-text" );
		_list = Add.Panel( "bone-merge-list" );

		var buttons = Add.Panel( "modeldoc-tool-bar" );
		buttons.AddChild( new PanelButton( "Add", "add", "flatbutton", AddModels ) );
		buttons.AddChild( new PanelButton( "Clear", "delete_sweep", "flatbutton", Clear ) );

		var configs = Add.Panel( "modeldoc-tool-bar" );
		configs.AddChild( new PanelButton( "Load", "folder_open", "flatbutton", () => LoadConfig( replace: true ) )
		{
			Tooltip = "Replace the list from a bone merge config prefab"
		} );
		configs.AddChild( new PanelButton( "Merge", "merge", "flatbutton", () => LoadConfig( replace: false ) )
		{
			Tooltip = "Add a bone merge config prefab to the list"
		} );
		configs.AddChild( new PanelButton( "Save As Config", "save", "flatbutton", SaveConfig )
		{
			Tooltip = "Save the list as a bone merge config prefab"
		} );
	}

	public void Refresh()
	{
		_list.DeleteChildren( true );

		var models = _preview.MergedModels;
		if ( models.Count == 0 )
		{
			_list.Add.Label( "No merged models.", "modeldoc-tool-empty" );
			return;
		}

		foreach ( var path in models )
		{
			var row = _list.Add.Panel( "bone-merge-row" );
			row.AddChild( new PanelLabel( path, "grow" ) { Tooltip = path } );
			var remove = row.AddChild( new PanelButton( null, "delete", "iconbutton compact", () =>
			{
				_preview.RemoveMergedModel( path );
				Refresh();
			} ) );
			remove.Tooltip = "Remove";
		}
	}

	private static string ProjectRoot => Project.Current?.GetRootPath();

	private async void AddModels()
	{
		if ( PanelWindow.FromPanel( this ) is not { } window || await window.PickOpenFiles( ProjectRoot, "Model|vmdl" ) is not { Length: > 0 } files )
			return;

		foreach ( var file in files )
			_preview.AddMergedModel( AssetSystem.FindByPath( file )?.Path ?? file );

		Refresh();
	}

	private void Clear()
	{
		_preview.ClearMergedModels();
		Refresh();
	}

	private const string ConfigName = "bone_merge";

	// Bone merge lists live in a DynamicConfigList holding an EditorDynamicConfig named bone_merge with ConfigAttachedModel children
	private async void LoadConfig( bool replace )
	{
		if ( PanelWindow.FromPanel( this ) is not { } window || await window.PickOpenFile( ProjectRoot, Filter ) is not { } path )
			return;

		try
		{
			var document = ModelDocDocument.Load( path );
			var models = document.RootNode.SelfAndDescendants()
				.Where( x => x.ClassName == "ConfigAttachedModel" )
				.Select( x => x.TryGetMember( "model_name", out var value ) && value is Kv3StringValue text ? text.Value : "" )
				.Where( x => !string.IsNullOrWhiteSpace( x ) )
				.ToArray();

			if ( replace )
				_preview.ClearMergedModels();

			foreach ( var model in models )
				_preview.AddMergedModel( model );

			Refresh();
		}
		catch ( Exception e )
		{
			ModelDocDialog.Confirm( this, "Load Failed", $"Could not read '{path}': {e.Message}", "OK" );
		}
	}

	private async void SaveConfig()
	{
		var models = _preview.MergedModels.ToArray();
		if ( models.Length == 0 || PanelWindow.FromPanel( this ) is not { } window || await window.PickSaveFile( ProjectRoot, Filter ) is not { } path )
			return;

		try
		{
			var document = ModelDocDocument.CreateEmpty();
			document.ExecuteEdit( "Bone Merge Config", doc =>
			{
				var list = doc.CreateNode( "DynamicConfigList", doc.RootNode );
				var config = doc.CreateNode( "EditorDynamicConfig", list );
				config.Rename( ConfigName );

				foreach ( var model in models )
				{
					var attached = doc.CreateNode( "ConfigAttachedModel", config );
					attached.SetMember( "model_name", new Kv3StringValue( model ) );
				}
			} );

			document.Save( path );
		}
		catch ( Exception e )
		{
			ModelDocDialog.Confirm( this, "Save Failed", $"Could not write '{path}': {e.Message}", "OK" );
		}
	}
}
