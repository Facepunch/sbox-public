using Sandbox.UI.Construct;

namespace Sandbox.UI;

/// <summary>
/// A virtual list of rows under sortable, draggable column headings. The owner supplies cell
/// contents and responds to the table's onsort event by assigning the newly ordered rows.
/// </summary>
[StyleSheet.Inline( "columnview", ".columnview { flex-grow: 1; min-height: 0; } .columnview .column-rows { flex-grow: 1; min-height: 0; } .columnview th.drop-target { background-color: #609fea55; }" )]
public sealed class ColumnView : Table
{
	sealed record Definition( string Key, string Width, string Alignment, Action<Panel, object> Fill );

	readonly List<Definition> definitions = [];
	readonly TableRow headings;

	/// <summary>
	/// The scrollable rows. Set Items and ItemHeight here.
	/// </summary>
	public VirtualList Rows { get; }

	/// <summary>
	/// Optionally creates a custom row for an item before its column cells are filled.
	/// </summary>
	public Func<Panel, object, TableRow> CreateRow { get; set; }

	/// <summary>
	/// Creates an empty column view.
	/// </summary>
	public ColumnView()
	{
		AddClass( "columnview" );
		headings = AddChild<TableHead>().AddChild<TableRow>();
		Rows = AddChild( new VirtualList { ItemHeight = 28, OnCreateCell = BuildRow } );
		Rows.AddClass( "column-rows" );
	}

	/// <summary>
	/// Adds a column with a stable sort key, a Table width such as 1fr or 100px, and a cell renderer.
	/// </summary>
	public void AddColumn( string key, string title, string width, Action<Panel, object> fill, string alignment = "left" )
	{
		ArgumentNullException.ThrowIfNull( fill );
		if ( definitions.Any( c => c.Key == key ) ) throw new ArgumentException( "Column keys must be unique.", nameof( key ) );
		definitions.Add( new( key, width, alignment, fill ) );
		var header = headings.AddChild( new Heading { Sort = key, Tooltip = title, Align = "left" } );
		header.Add.Label( title );
		UpdateColumns();
	}

	/// <summary>
	/// Moves a column and its cells to a zero-based position in the displayed order.
	/// </summary>
	public void MoveColumn( string key, int index )
	{
		var from = definitions.FindIndex( c => c.Key == key );
		if ( from < 0 ) throw new ArgumentException( "Unknown column key.", nameof( key ) );
		if ( index < 0 || index >= definitions.Count ) throw new ArgumentOutOfRangeException( nameof( index ) );
		if ( from == index ) return;
		var column = definitions[from];
		definitions.RemoveAt( from );
		definitions.Insert( index, column );
		headings.SetChildIndex( headings.GetChild( from ), index );
		MoveResizedWidth( from, index );
		UpdateColumns();
	}

	void UpdateColumns()
	{
		Columns = string.Join( " ", definitions.Select( c => c.Width ) );
		Align = string.Join( " ", definitions.Select( c => c.Alignment ) );
		Rows.RefreshCells();
	}

	void BuildRow( Panel cell, object item )
	{
		var row = CreateRow?.Invoke( cell, item ) ?? cell.AddChild<TableRow>();
		row.Style.Width = Length.Percent( 100 );
		row.Style.Height = Length.Percent( 100 );
		foreach ( var column in definitions )
			column.Fill( row.AddChild<TableCell>(), item );
	}

	internal override TableRow FirstBodyRow() => Rows.GetChild( 0 )?.GetChild( 0 ) as TableRow;

	sealed class Heading : TableHeader
	{
		/// <summary>
		/// Drag the heading onto a sibling to move its column.
		/// </summary>
		public override bool WantsDrag => true;

		bool CanDrop( PanelEvent e ) => e is not DropEvent && e.Target is Heading other && other != this && other.Parent == Parent;

		protected override void OnDragEnter( PanelEvent e )
		{
			if ( CanDrop( e ) ) AddClass( "drop-target" );
		}

		protected override void OnDragLeave( PanelEvent e ) => RemoveClass( "drop-target" );

		protected override void OnDrop( PanelEvent e )
		{
			RemoveClass( "drop-target" );
			if ( !CanDrop( e ) ) return;
			((ColumnView)Table.Of( this )).MoveColumn( ((Heading)e.Target).Sort, Parent.GetChildIndex( this ) );
			e.StopPropagation();
		}
	}
}
