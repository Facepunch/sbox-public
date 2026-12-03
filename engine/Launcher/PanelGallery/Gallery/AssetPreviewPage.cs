namespace Sandbox.PanelGallery;

sealed class AssetPreviewPage : GalleryPage
{
	internal AssetPreviewPage() : base( "Asset Preview", "Drag to orbit a model or pan a texture. Scroll to zoom. Double-click to fit." )
	{
		var preview = Case( "Preview", true ).AddChild<AssetPreviewPanel>();
		preview.Style.Set( "width: 100%; height: 340px;" );

		const string desk = "models/dev/gordon_at_desk.vmdl";
		var assets = Case( "Choose an asset" );
		assets.AddChild( new Sandbox.UI.Button( "Gordon at desk", () => preview.Asset = Model.Load( desk ) ) );
		assets.AddChild( new Sandbox.UI.Button( "Box", () => preview.Asset = Model.Load( "models/dev/box.vmdl" ) ) );
		assets.AddChild( new Sandbox.UI.Button( "Light cookie", () => preview.Asset = Texture.Load( "textures/lightcookies/kenney/circle_c_streaks.png", false ) ) );
		assets.AddChild( new Sandbox.UI.Button( "Beam", () => preview.Asset = Texture.Load( "textures/beams/bits.png", false ) ) );
		assets.AddChild( new Sandbox.UI.Button( "Clear", () => preview.Asset = null ) );
		preview.Asset = Model.Load( desk );
	}
}
