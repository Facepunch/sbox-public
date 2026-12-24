using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.IO;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Keep the editor's asset thumbnail and drop handling. Browse with panels so no widget dialog is needed.</summary>
[StyleSheet.Inline( "shadergraph-image", """
	.shadergraph-image { flex-shrink: 1; overflow: hidden; }
	.shadergraph-image > .name { flex-shrink: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
	.shadergraph-image > .path { display: none; }
	.shadergraph-image > .thumb { width: 18px; height: 18px; }
	""" )]
internal sealed class TextureField : AssetPathControl
{
	private const string FolderKey = "ShaderGraph.TextureFolder";
	private static HashSet<string> extensions;

	public TextureField( SerializedProperty property )
	{
		ElementName = "assetpathcontrol";
		AddClass( "shadergraph-image" );
		Property = property;
	}

	protected override void BuildContent( string resource, Asset asset )
	{
		if ( asset != null || string.IsNullOrWhiteSpace( resource ) || !GraphAssets.ImageExists( resource, out _ ) )
		{
			base.BuildContent( resource, asset );
			return;
		}

		// Mounted packages can supply a valid texture without an editor asset or thumbnail.
		SetClass( "missing", false );
		Add.Icon( "image", "icon" );
		Add.Label( Path.GetFileName( resource ), "name" );
	}

	protected override void OnClick( MousePanelEvent e )
	{
		e.StopPropagation();
		Open();
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		e.StopPropagation();
		var path = Property.GetValue<string>();
		if ( string.IsNullOrEmpty( path ) ) return;
		var popup = new GraphPopup( this, 180 );
		popup.AddClass( "dropdown" );
		popup.AddOption( "Copy path", "content_copy", () => UI.Clipboard.SetText( path ) ).AddClass( "row" );
		popup.AddOption( "Clear image", "backspace", () => Property.SetValue( "" ) ).AddClass( "row" );
	}

	internal static bool IsImage( string path )
	{
		// The asset registry can be unavailable during startup. Don't cache an empty list.
		if ( string.IsNullOrEmpty( path ) || AssetType.ImageFile is not {} image ) return false;
		extensions ??= new( image.FileExtensions, StringComparer.OrdinalIgnoreCase ) { "vtex" };
		return extensions.Contains( Path.GetExtension( path ).TrimStart( '.' ) ) &&
			!path.EndsWith( ".generated.vtex", StringComparison.OrdinalIgnoreCase ) &&
			!path.EndsWith( "_c.t.png", StringComparison.OrdinalIgnoreCase );
	}

	internal async void Open()
	{
		var popup = new GraphPopup( this, 660, alignRight: true );
		popup.Style.Padding = 10;
		var browser = popup.AddChild<UI.FileBrowser>();
		browser.Style.Height = 374;
		var footer = popup.AddChild<UI.Toolbar>();
		footer.Style.MarginTop = 8;
		var path = footer.AddChild<UI.TextEntry>();
		path.Placeholder = "Mounted texture path";
		path.Tooltip = "Select an image above or paste a mounted texture path. Press Enter to apply.";
		path.Style.FlexGrow = 1;
		path.Style.FlexShrink = 1;
		var current = Property.GetValue<string>() ?? "";
		var mixed = Property.IsMultipleDifferentValues;
		path.Text = current;
		var clear = footer.AddButton( "", "backspace", () => Choose( "" ) );
		clear.Tooltip = "Clear the image and use the default color.";
		clear.Disabled = !mixed && current.Length == 0;
		var apply = footer.AddButton( "Apply", "check", () => Choose( path.Text ) );
		apply.Tooltip = "Assign the selected texture.";
		path.AddEventListener( "onsubmit", () =>
		{
			if ( !apply.Disabled ) Choose( path.Text );
		} );
		path.OnTextEdited = UpdateApply;
		UpdateApply( current );
		var status = browser.Add.Label( "Finding textures..." );

		try
		{
			var folder = path.Text.Length > 0 ? Path.GetDirectoryName( path.Text ) : ProjectCookie.GetString( FolderKey );
			var source = new TextureFolderSource( new FileSystemBrowserSource( FileSystem.Mounted, "Textures" ), IsImage );
			var location = await System.Threading.Tasks.Task.Run( () =>
			{
				source.EnsureIndex();
				return source.NearestFolder( folder?.Replace( '\\', '/' ) );
			} );
			if ( !popup.IsValid ) return;
			status.Delete( true );
			browser.Grid.GetThumbnail = file => AssetSystem.FindByPath( file ) == null ? null : Texture.Load( $"thumb:{file}" );
			browser.Source = source;
			browser.Navigation.Navigate( location );
			browser.Grid.SelectedFile = path.Text;
			browser.OnFolderChanged = folder => ProjectCookie.Set( FolderKey, folder );
			browser.OnFilePicked = file =>
			{
				path.Text = file;
				UpdateApply( file );
			};
			browser.Grid.OnFileActivated = Choose;
		}
		catch ( Exception error )
		{
			if ( popup.IsValid ) popup.Add.Label( error.Message );
		}

		void UpdateApply( string file ) => apply.Disabled = !mixed && file == current;

		void Choose( string file )
		{
			if ( !popup.IsValid ) return;
			popup.Delete();
			Property.SetValue( file );
		}
	}
}
