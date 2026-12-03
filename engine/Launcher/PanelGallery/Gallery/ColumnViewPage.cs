namespace Sandbox.PanelGallery;

sealed class ColumnViewPage : GalleryPage
{
	sealed record Player( string Name, int Score, int Ping );

	internal ColumnViewPage() : base( "Column View", "Drag headings to reorder the columns. Click a heading to sort the rows." )
	{
		var view = Case( "Players", true ).AddChild<ColumnView>();
		view.Style.Set( "height: 240px; width: 100%;" );
		view.AddColumn( "name", "Name", "1fr", ( cell, item ) => cell.Add.Label( ((Player)item).Name ) );
		view.AddColumn( "score", "Score", "25%", ( cell, item ) => cell.Add.Label( ((Player)item).Score.ToString() ), "right" );
		view.AddColumn( "ping", "Ping", "25%", ( cell, item ) => cell.Add.Label( $"{((Player)item).Ping} ms" ), "right" );
		Player[] players = [new( "Alex", 64, 24 ), new( "Blair", 88, 36 ), new( "Cameron", 40, 16 )];
		void Sort( TableSort sort )
		{
			view.SortColumn = sort.Column;
			view.SortDescending = sort.Descending;
			var rows = sort.Column switch
			{
				"score" => players.OrderBy( p => p.Score ),
				"ping" => players.OrderBy( p => p.Ping ),
				_ => players.OrderBy( p => p.Name )
			};
			view.Rows.Items = sort.Descending ? rows.Reverse() : rows;
		}
		view.AddEventListener( "onsort", e => Sort( (TableSort)e.Value ) );
		Sort( new TableSort( "name", false ) );
	}
}
