using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// A resource property that shows all available options in a grid
/// </summary>
public class UIResourceGrid : BaseControl
{
	const int MaxItemsWithoutScrolling = 9;

	readonly List<Cell> _cells = new();
	string _extension;
	string _rendered;

	public override bool SupportsMultiEdit => false;

	public override void Rebuild()
	{
		DeleteChildren( true );
		_cells.Clear();

		if ( Property is null ) return;
		if ( !Property.TryGetAttribute<ResourceSelectAttribute>( out var attribute ) ) return;

		_extension = string.IsNullOrEmpty( attribute.Extension ) ? null : $".{attribute.Extension}";

		var resources = ResourceLibrary.GetAll<Resource>()
			.Where( x => HasExtension( x.ResourcePath ) )
			.OrderBy( x => x.ResourcePath, StringComparer.OrdinalIgnoreCase )
			.ToList();

		foreach ( var resource in resources )
		{
			var cell = AddChild( new Cell( resource, OnPicked ) );
			_cells.Add( cell );
		}

		SetClass( "empty", _cells.Count == 0 );
		SetClass( "scrolls", _cells.Count > MaxItemsWithoutScrolling );
		_rendered = null;
		UpdateSelection();
	}

	bool HasExtension( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return false;
		if ( string.IsNullOrEmpty( _extension ) ) return true;

		return System.IO.Path.GetExtension( path ).Equals( _extension, StringComparison.OrdinalIgnoreCase );
	}

	void OnPicked( Resource resource )
	{
		Property.As.String = resource.ResourcePath;
		UpdateSelection();
	}

	public override void Tick()
	{
		base.Tick();

		if ( Property is null ) return;

		if ( Property.As.String != _rendered )
			UpdateSelection();
	}

	void UpdateSelection()
	{
		_rendered = Property?.As.String;

		foreach ( var cell in _cells )
			cell.SetClass( "selected", cell.Matches( _rendered ) );
	}

	/// <summary>
	/// One pickable resource
	/// </summary>
	class Cell : Panel
	{
		readonly Resource _resource;
		readonly Action<Resource> _onPicked;
		readonly string _title;
		readonly string _description;

		public Cell( Resource resource, Action<Resource> onPicked )
		{
			_resource = resource;
			_onPicked = onPicked;

			_title = resource.ResourceName;
			if ( ResourceLibrary.Get<GameResource>( resource.ResourcePath ) is IDefinitionResource definition )
			{
				_title = definition.Title;
				_description = definition.Description;
			}

			AddClass( "resource-cell" );

			_thumbPath = $"thumb:{resource.ResourcePath}";
			UpdateThumb();
		}

		readonly string _thumbPath;
		Texture _thumb;

		public override void Tick()
		{
			base.Tick();
			UpdateThumb();
		}

		/// <summary>
		/// Streamed in through <see cref="ThumbnailLoader"/> once on screen, a style url would render every
		/// resource's thumbnail on the frame the grid first shows.
		/// </summary>
		void UpdateThumb()
		{
			// Asked for every frame: the loader disposes thumbnails nobody asks for, and loads them again when they're back
			var state = ThumbnailLoader.Get( _thumbPath, IsVisible, out var texture );
			SetClass( "thumb-loading", state == ThumbnailLoader.State.Loading );
			if ( ReferenceEquals( texture, _thumb ) ) return;

			Style.SetBackgroundImage( texture );
			_thumb = texture;
		}

		public bool Matches( string path ) => !string.IsNullOrEmpty( path ) && path.Equals( _resource.ResourcePath, StringComparison.OrdinalIgnoreCase );

		protected override void OnClick( MousePanelEvent e )
		{
			base.OnClick( e );

			_onPicked?.Invoke( _resource );
		}

		public override bool HasTooltip => true;

		protected override Panel CreateTooltipPanel()
		{
			var description = string.IsNullOrWhiteSpace( _description ) ? "#ui.resource.no_description" : _description;

			var tip = new UIHintPanel( _title, description );
			tip.Parent = FindRootPanel();

			return tip;
		}
	}
}
