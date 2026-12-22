using System;

namespace Editor;

/// <summary>
/// The bars down the right and along the bottom of something that scrolls: whether each is there, and the space that leaves.
/// </summary>
internal sealed class ScrollBarPair
{
	readonly Widget _owner;
	readonly Action _changed;

	bool _arranging;

	/// <param name="owner">What scrolls. The bars are children of it.</param>
	/// <param name="changed">Called when a bar came or went, or a mode changed, so there's another amount of space.</param>
	public ScrollBarPair( Widget owner, Action changed )
	{
		_owner = owner;
		_changed = changed;

		Vertical = new ScrollBar( owner, vertical: true ) { Name = "qt_scrollarea_vcontainer" };
		Horizontal = new ScrollBar( owner, vertical: false ) { Name = "qt_scrollarea_hcontainer" };
		Vertical.Visible = false;
		Horizontal.Visible = false;

		Vertical.RangeChanged = Changed;
		Horizontal.RangeChanged = Changed;
	}

	public ScrollBar Vertical { get; }
	public ScrollBar Horizontal { get; }

	public ScrollbarMode VerticalMode
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Changed();
		}
	}

	public ScrollbarMode HorizontalMode
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Changed();
		}
	}

	static bool Wants( ScrollBar bar, ScrollbarMode mode ) => mode switch
	{
		ScrollbarMode.On => true,
		ScrollbarMode.Off => false,
		_ => bar.Maximum > bar.Minimum
	};

	void Changed()
	{
		if ( _arranging ) return;
		_changed();
	}

	/// <summary>
	/// The space for the contents, without a bar that isn't always there.
	/// </summary>
	public LayoutSize LargestArea => new(
		_owner.Geometry.Width - (VerticalMode == ScrollbarMode.On ? Vertical.Thickness : 0),
		_owner.Geometry.Height - (HorizontalMode == ScrollbarMode.On ? Horizontal.Thickness : 0) );

	/// <summary>
	/// The space the bars leave for the contents as they are.
	/// </summary>
	public LayoutSize Area => new LayoutSize(
		_owner.Geometry.Width - (Vertical.Hidden ? 0 : Vertical.Thickness),
		_owner.Geometry.Height - (Horizontal.Hidden ? 0 : Horizontal.Thickness) ).AtLeast( default );

	/// <summary>
	/// Show the bars that are needed and put them where they go. True if that changed the space for the contents.
	/// </summary>
	public bool Arrange()
	{
		if ( _arranging ) return false;
		_arranging = true;

		var before = Area;
		var vertical = Wants( Vertical, VerticalMode );
		var horizontal = Wants( Horizontal, HorizontalMode );

		if ( Vertical.Hidden == vertical ) Vertical.Visible = vertical;
		if ( Horizontal.Hidden == horizontal ) Horizontal.Visible = horizontal;

		var area = Area;
		var size = _owner.Geometry.Size;
		if ( vertical ) Vertical.SetGeometry( new LayoutRect( area.Width, 0, size.Width - area.Width, area.Height ) );
		if ( horizontal ) Horizontal.SetGeometry( new LayoutRect( 0, area.Height, area.Width, size.Height - area.Height ) );

		// In front of whatever was added since
		if ( vertical ) Vertical.Raise();
		if ( horizontal ) Horizontal.Raise();

		_arranging = false;
		return area != before;
	}

	/// <summary>
	/// The least something with these can be: the bars, and a little to see.
	/// </summary>
	public LayoutSize MinimumSize => new( Vertical.Thickness + Horizontal.Thickness * 3, Horizontal.Thickness + Vertical.Thickness * 3 );
}
