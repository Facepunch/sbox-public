namespace Sandbox.UI;

// A drag can outlive its original cell when the list refreshes.
internal sealed class VirtualSelectionEvent( BaseVirtualPanel target ) : SelectionEvent( "ondragselect", target );

internal class Selection
{
	Panel SelectionStart;
	Vector2 SelectionStartPos;
	Vector2 SelectionEndPos;
	BaseVirtualPanel SelectionList;

	public void UpdateSelection( Panel root, Panel hovered, bool dragging, bool started, bool ended, Vector2 pos )
	{
		if ( SelectionList is { IsValid: false } )
		{
			SelectionList = null;
			SelectionStart = null;
		}

		if ( started )
		{
			SelectionList?.UnselectAllInChildren();
			SelectionList = null;
			SelectionStart = null;

			if ( hovered == null )
				return;

			ClearSelection();

			SelectionStart = hovered;
			for ( var panel = hovered; panel != null; panel = panel.Parent )
			{
				if ( panel is BaseVirtualPanel list && list.AllowChildSelection )
				{
					if ( list.BeginSelection( hovered ) ) SelectionList = list;
					break;
				}
			}

			var origin = SelectionList ?? SelectionStart;
			SelectionStartPos = origin.ScreenPositionToPanelPosition( pos ) + (SelectionList?.ScrollOffset ?? Vector2.Zero);
			SelectionEndPos = SelectionStartPos;
			return;
		}

		if ( SelectionStart == null )
			return;

		if ( dragging || ended )
		{
			var origin = SelectionList ?? SelectionStart;
			var scrollOffset = SelectionList?.ScrollOffset ?? Vector2.Zero;
			var endPos = origin.ScreenPositionToPanelPosition( pos ) + scrollOffset;
			if ( endPos != SelectionEndPos )
			{
				SelectionEndPos = endPos;
				if ( SelectionList is not null && !SelectionStart.IsValid )
					SelectionStart = SelectionList;

				var e = SelectionStart == SelectionList
					? new VirtualSelectionEvent( SelectionList )
					: new SelectionEvent( "ondragselect", SelectionStart );

				e.StartPoint = origin.PanelPositionToScreenPosition( SelectionStartPos - scrollOffset );
				e.EndPoint = pos;
				e.SelectionRect = new Rect( e.StartPoint ).AddPoint( e.EndPoint );

				SelectionStart.CreateEvent( e );
			}
		}

		if ( ended && SelectionList is not null )
		{
			SelectionStart.RunPendingEvents();
			SelectionList.EndSelection();
			SelectionStart = null;
		}
	}

	internal void EndSelection()
	{
		if ( SelectionList is null ) return;

		SelectionList.EndSelection();
		SelectionStart = null;
		SelectionList = null;
	}

	void ClearSelection()
	{

	}
}
