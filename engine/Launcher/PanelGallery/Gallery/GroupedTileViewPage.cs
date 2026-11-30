namespace Sandbox.PanelGallery;

sealed class GroupedTileViewPage : GalleryPage
{
	internal GroupedTileViewPage() : base( "Grouped Tile View", "Group tiles under your own titles. Click an icon to select it." )
	{
		var grid = Case( "Spawn icons", true ).AddChild<GroupedTileView>();
		grid.Style.Set( "width: 100%; height: 330px;" );
		grid.ItemSize = new( 96, 64 );
		grid.StyleSheet.Parse( ".groupedtileview .button .icon { font-size: 28px; }" );
		grid.Items = new object[]
		{
			new TileGroupHeading( "Props" ), ("Chair", "chair"), ("Crate", "inventory_2"), ("Lamp", "light"),
			new TileGroupHeading( "Vehicles" ), ("Car", "directions_car"), ("Boat", "directions_boat")
		};
		var output = Output();
		grid.OnCreateCell = ( cell, value ) =>
		{
			var (name, icon) = ((string, string))value;
			var button = cell.AddChild( new Sandbox.UI.Button( name, icon ) );
			button.Style.Set( "width: 100%; height: 100%; flex-direction: column; align-items: center; justify-content: center;" );
			button.AddEventListener( "onclick", () => output.Text = name );
		};
	}
}
