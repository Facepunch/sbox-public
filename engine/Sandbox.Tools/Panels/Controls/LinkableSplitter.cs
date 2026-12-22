namespace Editor;

/// <summary>
/// Splitter that can be linked to move alongside others
/// </summary>
public class LinkableSplitter : Splitter
{
	readonly List<LinkableSplitter> _linked = new();

	/// <summary>
	/// A splitter with its widgets side by side, or on top of each other.
	/// </summary>
	public LinkableSplitter( Orientation orientation, Widget parent ) : base( parent )
	{
		SetOrientation( orientation == Orientation.Horizontal );
	}

	/// <summary>
	/// Keep the two of them the same: dragging a handle in either moves it in the other.
	/// </summary>
	public void LinkWith( LinkableSplitter other )
	{
		if ( other == this || _linked.Contains( other ) ) return;

		_linked.Add( other );
		other._linked.Add( this );
	}

	private protected override void OnHandleMoved()
	{
		base.OnHandleMoved();

		var sizes = CurrentSizes();
		_linked.RemoveAll( static x => !x.IsValid );

		foreach ( var other in _linked )
		{
			if ( other.IsHorizontal == IsHorizontal ) other.SetSizes( sizes );
		}
	}
}
