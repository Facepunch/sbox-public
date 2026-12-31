using Editor.AssetPickers;
using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.IO;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Use the editor's asset picker for images and textures, including paths supplied by packages.</summary>
[StyleSheet.Inline( "shadergraph-image", """
	.shadergraph-image { flex-shrink: 1; overflow: hidden; }
	.shadergraph-image > .name { flex-shrink: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
	.shadergraph-image > .path { display: none; }
	.shadergraph-image > .thumb { width: 18px; height: 18px; }
	""" )]
internal sealed class TextureField : AssetPathControl
{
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
		if ( !Property.IsEditable ) return;

		// The material compiler needs source files for texture defaults. It cannot bake mount:// resources.
		var picker = new GenericPicker( null, [AssetType.Texture, AssetType.ImageFile], new() { EnableMounts = false } );
		picker.Title = "Select Image";
		// Only a confirmed selection should create an undo step.
		picker.OnAssetPicked = assets =>
		{
			if ( IsValid && !IsDeleting && assets is [var asset] )
				Property.SetValue( asset.RelativePath );
		};
		picker.ShowFor( this );
		picker.SetSelection( Property.GetValue<string>() );
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		e.StopPropagation();
		var path = Property.GetValue<string>() ?? "";
		var editable = Property.IsEditable;
		if ( !editable && path.Length == 0 ) return;

		var popup = new GraphPopup( this, 320, alignRight: true );
		popup.AddClass( "dropdown" );

		if ( editable )
		{
			// Some package textures have no entry in the asset browser.
			var entry = popup.AddChild( new UI.TextEntry { Text = path, Placeholder = "Texture path" } );
			entry.Tooltip = "Enter a texture path and press Enter to apply.";
			entry.AddEventListener( "onsubmit", () =>
			{
				Property.SetValue( entry.Text );
				popup.Delete();
			} );
			entry.Focus();
		}

		if ( path.Length == 0 ) return;
		popup.AddOption( "Copy path", "content_copy", () => UI.Clipboard.SetText( path ) ).AddClass( "row" );
		if ( editable ) popup.AddOption( "Clear image", "backspace", () => Property.SetValue( "" ) ).AddClass( "row" );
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
}
