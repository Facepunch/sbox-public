using System;

namespace Editor;

public partial class Widget
{
	// On screen, or would be if its window weren't minimized
	bool _visible;

	// It's this widget that's hidden, not something it's in
	bool _hidden = true;

	// Somebody showed or hid it, rather than its parent
	bool _shownOrHidden;

	bool _showing;

	/// <summary>
	/// Whether this widget is visible or not, in the tree. This will return false if a parent is hidden. You 
	/// might want to set Hidden if you're looking to check local visible status on a widget.
	/// </summary>
	public bool Visible
	{
		get => IsValid && _visible;
		set
		{
			if ( !IsValid ) return;
			SetVisible( value );
		}
	}

	/// <summary>
	/// Whether this widget is hidden. This differs from Visible because this will return the state for
	/// this particular widget, where as Visible returns false if a parent is hidden etc.
	/// </summary>
	public bool Hidden
	{
		get => IsValid && _hidden;
		set
		{
			if ( !IsValid ) return;
			SetVisible( !value );
		}
	}

	internal bool IsExplicitlyHidden => _hidden && _shownOrHidden;

	/// <summary>
	/// Make this widget visible.
	/// </summary>
	public virtual void Show()
	{
		if ( !IsValid ) return;
		SetVisible( true );
	}

	/// <summary>
	/// Make this widget not visible.
	/// </summary>
	public virtual void Hide()
	{
		if ( !IsValid ) return;
		SetVisible( false );
	}

	/// <summary>
	/// A layout took this in: show it, unless something else decides by then.
	/// </summary>
	internal void ShowLater()
	{
		if ( _showPosted ) return;
		_showPosted = true;
		PostedEvents.Show( this );
	}

	bool _showPosted;

	/// <summary>
	/// It's on its way to being visible.
	/// </summary>
	private protected bool Appearing => _showing;

	internal void RunShowLater()
	{
		_showPosted = false;
		if ( !IsValid || _shownOrHidden ) return;
		SetVisible( true );
	}

	void SetVisible( bool visible )
	{
		if ( _shownOrHidden && _hidden == !visible ) return;

		using var _ = PostedEvents.Dispatch();

		if ( visible ) BecomeShown();
		else BecomeHidden();
	}

	void BecomeShown()
	{
		var wasHidden = _hidden;
		_shownOrHidden = true;
		_hidden = false;

		Polish();

		// Measured before anything appears, so nothing is seen moving into place
		if ( wasHidden ) UpdateGeometry( true );
		_layout?.Activate();

		if ( !IsWindow )
		{
			for ( var parent = _parent; parent is { _visible: true, _layout: { } layout, _showing: false }; parent = parent._parent )
			{
				layout.Activate();
				if ( parent.IsWindow ) break;
			}
		}

		// Nobody said how big it is and no layout will: as big as it wants to be
		if ( !_resized && (IsWindow || _parent?._layout is null) )
		{
			FitContents();
			_resized = false;
		}

		// Nor where it is
		if ( IsWindow && !_moved && WindowType != WindowFlags.Popup ) PlaceWindow();

		if ( IsWindow || _parent is { _visible: true } ) Appear();
	}

	/// <summary>
	/// It's on screen from here, and so is everything in it that isn't hidden.
	/// </summary>
	void Appear()
	{
		_showing = true;

		if ( _pendingMove ) SendMove();
		if ( _pendingResize ) SendResize();
		ArrangeParts( true );

		_visible = true;
		SyncPanelVisible();

		// A child can be added, moved or hidden by another one appearing
		using ( var children = new PooledList<Widget>( _children ) )
		{
			foreach ( var child in children.List )
			{
				if ( child._parent != this || child.IsHiddenOrWindow || child._visible ) continue;

				if ( child._shownOrHidden )
				{
					child._layout?.Activate();
					child.Appear();
				}
				else
				{
					child.SetVisible( true );
				}
			}
		}

		Guard.Run( this, static x => x.OnVisibilityChanged( true ) );
		if ( IsWindow && _visible ) OpenHost();

		_showing = false;
		Update();
		WidgetInput.OnShown( this );
	}

	void BecomeHidden()
	{
		_shownOrHidden = true;
		if ( _hidden ) return;
		_hidden = true;

		Disappear();

		if ( IsWindow || _parent is not { } parent ) return;
		if ( parent._layout is { } layout ) layout.Invalidate();
		else if ( parent._visible ) parent.RequestLayout();
	}

	void Disappear()
	{
		var wasVisible = _visible;

		if ( IsWindow ) HideHost();

		_visible = false;
		SyncPanelVisible();

		if ( !wasVisible ) return;

		Guard.Run( this, static x => x.OnVisibilityChanged( false ) );

		using ( var children = new PooledList<Widget>( _children ) )
		{
			foreach ( var child in children.List )
			{
				if ( child._parent == this && child is { _hidden: false, IsWindow: false, _visible: true } ) child.Disappear();
			}
		}

		WidgetInput.OnHidden( this );
		if ( FocusIsInside ) MoveFocusOut();
	}

	/// <summary>
	/// Called when the visibility of this widget changes.
	/// </summary>
	public event Action<bool> VisibilityChanged;

	/// <summary>
	/// Called when the visibility of this widget changes.
	/// </summary>
	protected virtual void OnVisibilityChanged( bool visible )
	{
		VisibilityChanged?.Invoke( visible );
	}
}

/// <summary>
/// A copy of a list to go through while the real one may change, reused once disposed.
/// </summary>
internal readonly ref struct PooledList<T>
{
	static readonly Stack<List<T>> _pool = new();

	public List<T> List { get; }

	public PooledList( List<T> from )
	{
		List = _pool.Count > 0 ? _pool.Pop() : new List<T>( 32 );
		List.AddRange( from );
	}

	public void Dispose()
	{
		List.Clear();
		_pool.Push( List );
	}
}
