using Sandbox.Internal;

namespace Sandbox.UI;

public partial class Panel
{
	IPanel IPanel.Parent => Parent;
	IEnumerable<IPanel> IPanel.Children => Children;
	int IPanel.ChildrenCount => ChildrenCount;
	string IPanel.ElementName => ElementName;

	bool IPanel.IsMainMenu => UIHost.IsMenu();
	bool IPanel.IsGame => !UIHost.IsMenu();
	bool IPanel.IsVisible => IsVisible;
	bool IPanel.IsVisibleSelf => IsVisibleSelf;
	string IPanel.Classes => Classes;
	Rect IPanel.Rect => LayoutToScreen( Box.Rect );
	Rect IPanel.OuterRect => LayoutToScreen( Box.RectOuter );
	Rect IPanel.InnerRect => LayoutToScreen( Box.RectInner );
	Matrix? IPanel.GlobalMatrix => GlobalMatrix;
	bool IPanel.WantsPointerEvents => (ComputedStyle?.PointerEvents ?? PointerEvents.None) == PointerEvents.All;

	IPanel IPanel.GetPanelAt( Vector2 point, bool visibleOnly, bool needPointerEvents ) => GetPanelAt( point, visibleOnly, needPointerEvents );
	bool IPanel.IsAncestor( IPanel panel ) => IsAncestor( panel as Panel );

	// Box is where layout put the panel, transforms move it from there
	Rect LayoutToScreen( Rect rect ) => GlobalMatrixInverted?.Transform( rect ) ?? rect;

	Panel GetPanelAt( Vector2 point, bool visibleOnly, bool needPointerEvents = false )
	{
		if ( this is RootPanel root && root.FindFixedPanelAt( point, visibleOnly, needPointerEvents ) is { } overlayHit ) return overlayHit;
		if ( visibleOnly && !IsVisible ) return null;

		point = LocalMatrix?.Transform( point ) ?? point;

		if ( !IsInside( point ) ) return null;
		if ( FindScrollbarAt( point, visibleOnly, needPointerEvents ) is { } scrollbarHit ) return scrollbarHit;

		Panel bestSelection = this;

		SortRenderChildren();
		if ( _renderChildren is not null )
		{
			for ( int i = _renderChildren.Count - 1; i >= 0; i-- )
			{
				var child = _renderChildren[i];
				if ( child.IsFixed ) continue;
				var p = child.GetPanelAt( point, visibleOnly, needPointerEvents );

				if ( !p.IsValid() ) continue;

				bestSelection = p;
				break;
			}
		}

		if ( bestSelection == this && needPointerEvents && !(this as IPanel).WantsPointerEvents )
			return null;

		return bestSelection;
	}

	int Depth => 1 + (Parent?.Depth ?? 0);

	void IPanel.Delete( bool immediate ) => Delete( immediate );

	/// <summary>
	/// Pin the panel to a spot on its UI, offset from a position - a tooltip beside the cursor.
	/// The alignment says which side of the position the panel sits on. This wouldn't be needed
	/// if we could expose the styles. Which we should do.
	/// </summary>
	internal void SetAbsolutePosition( TextFlag alignment, Vector2 position, float offset )
	{
		var size = UISystem.Size;

		Style.Left = null;
		Style.Right = null;
		Style.Top = null;
		Style.Bottom = null;

		if ( (alignment & TextFlag.Left) != 0 )
		{
			Style.Right = ((size.x - position.x) + offset) * ScaleFromScreen;
		}

		if ( (alignment & TextFlag.Right) != 0 )
		{
			Style.Left = (offset + position.x) * ScaleFromScreen;
		}

		if ( (alignment & TextFlag.Top) != 0 )
			Style.Bottom = ((size.y - position.y) + offset) * ScaleFromScreen;

		if ( (alignment & TextFlag.Bottom) != 0 )
			Style.Top = (offset + position.y) * ScaleFromScreen;
	}
}
