using UI = Sandbox.UI;

namespace Editor.RectEditor;

public sealed class MaterialReference : Panel
{
	private readonly UI.Image preview;
	private readonly UI.Button picker;
	private readonly UI.Button references;
	private readonly Action<Asset> onChanged;
	private Asset selected;
	private IReadOnlyCollection<Asset> materials;

	internal MaterialReference( PanelWindow host, Action<Asset> onChanged )
	{
		this.onChanged = onChanged;
		AddClass( "material-reference" );
		var toolbar = AddChild<UI.Toolbar>();
		picker = toolbar.AddButton( "Choose Material...", "folder_open", async () =>
		{
			var file = await host.PickOpenFile( Project.Current.GetAssetsPath(), "Materials|vmat" );
			if ( IsValid && !string.IsNullOrEmpty( file ) ) TrySelect( file );
		} );
		toolbar.AddSpacer();
		references = toolbar.AddButton( "", "arrow_drop_down", () => PanelAssetEditor.ContextMenu( references, menu =>
		{
			foreach ( var asset in materials )
				menu.AddOption( asset.Name, () => Select( asset ) ).Checked = asset == selected;
		} ) );
		references.Tooltip = "Materials using this layout";
		preview = AddChild<UI.Image>();
		preview.AddEventListener( "onclick", () => picker.Click() );
		AddEventListener( "onrightclick", () => PanelAssetEditor.ContextMenu( this, BuildMenu ) );
		AddEventListener( "ondrop", e =>
		{
			if ( e is not UI.DropEvent { Files.Count: > 0 } drop ) return;
			if ( AssetSystem.FindByPath( drop.Files[0] ) is not { AssetType.FileExtension: "vmat" } material ) return;
			drop.Action = UI.DropAction.Copy;
			drop.StopPropagation();
			if ( drop.IsDrop ) Select( material );
		} );
	}

	private void BuildMenu( UI.Menu menu )
	{
		menu.AddOption( "Open in Editor", "edit", () => selected.OpenInEditor() ).Enabled = selected != null && !selected.IsProcedural;
		menu.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( selected, true ) ).Enabled = selected != null;
		menu.AddOption( "Copy", "file_copy", () => EditorUtility.Clipboard.Copy( selected.Path ) ).Enabled = selected != null;
		menu.AddOption( "Paste", "content_paste", () => TrySelect( EditorUtility.Clipboard.Paste() ) );
		menu.AddOption( "Clear", "backspace", () => Select( null ) ).Enabled = selected != null;
	}

	private void TrySelect( string path )
	{
		if ( AssetSystem.FindByPath( path ) is { AssetType.FileExtension: "vmat" } asset ) Select( asset );
	}

	private void Select( Asset asset )
	{
		selected = asset;
		picker.Text = asset?.Name ?? "Choose Material...";
		picker.Tooltip = asset?.Path ?? "Choose or drop a reference material";
		onChanged( asset );
	}

	internal void SetPreview( Texture texture ) => preview.Texture = texture;

	internal void SetReferences( IReadOnlyCollection<Asset> assets, Asset current = null )
	{
		materials = assets ?? [];
		references.Disabled = materials.Count == 0;
		Select( current ?? materials.FirstOrDefault() );
	}
}
