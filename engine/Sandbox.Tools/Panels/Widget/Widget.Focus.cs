using System;

namespace Editor;

public partial class Widget
{
	static int _lastFocusOrder;

	// Its turn when Tab is pressed: the order widgets were made in, or joined the window in
	int _focusOrder;

	Widget _focusProxy;

	/// <summary>
	/// Sets the focus mode for this widget. This determines both how it will get focus and whether it will receive keyboard input.
	/// </summary>
	public FocusMode FocusMode { get; set; }

	/// <summary>
	/// The widget that takes the keyboard focus when this one is given it.
	/// </summary>
	public Widget FocusProxy
	{
		get => _focusProxy;
		set
		{
			for ( var proxy = value; proxy is not null; proxy = proxy._focusProxy )
			{
				if ( proxy != this ) continue;
				Log.Warning( $"{this} can't be its own focus proxy" );
				return;
			}

			_focusProxy = value;
		}
	}

	internal Widget DeepestFocusProxy
	{
		get
		{
			var widget = this;
			while ( widget._focusProxy is { IsValid: true } proxy ) widget = proxy;
			return widget;
		}
	}

	/// <summary>
	/// Give this widget the keyboard. In a window that isn't the active one, it gets it when that becomes active.
	/// </summary>
	/// <param name="activateWindow">Make its window the active one.</param>
	public void Focus( bool activateWindow = true )
	{
		if ( !IsValid ) return;

		if ( activateWindow && !IsActiveWindow )
			GetWindow()._host?.Activate();

		SetFocus( FocusChangeReason.Other );
	}

	internal void SetFocus( FocusChangeReason reason )
	{
		if ( !Enabled ) return;

		var target = DeepestFocusProxy;
		if ( WidgetInput.FocusWidget == target ) return;

		target.GetWindow().FocusChild = target;

		if ( target.IsActiveWindow ) WidgetInput.SetFocus( target, reason );
	}

	/// <summary>
	/// The widget in this window that has the keyboard, or gets it when the window becomes active.
	/// </summary>
	internal Widget FocusChild
	{
		get => field is { IsValid: true } child && child.GetWindow() == this ? child : null;
		set;
	}

	void ForgetFocusChild()
	{
		var window = GetWindow();
		if ( window.FocusChild is { } child && (child == this || child.IsDescendantOf( this )) ) window.FocusChild = null;
	}

	/// <summary>
	/// Clear keyboard focus from this widget.
	/// </summary>
	public void Blur()
	{
		if ( !IsFocused ) return;

		GetWindow().FocusChild = null;
		WidgetInput.SetFocus( null, FocusChangeReason.Other );
	}

	/// <summary>
	/// Whether this widget has keyboard focus.
	/// </summary>
	public bool IsFocused => WidgetInput.FocusWidget is { } focus && focus == DeepestFocusProxy;

	/// <summary>
	/// Whether this widget is in the window that has the keyboard, or in a popup.
	/// </summary>
	public bool IsActiveWindow => IsValid && WidgetInput.IsActive( GetWindow() );

	bool FocusIsInside => WidgetInput.FocusWidget is { } focus && (focus == this || focus.IsDescendantOf( this ));

	/// <summary>
	/// The keyboard can't stay in here: give it to the next widget along, or nobody.
	/// </summary>
	void MoveFocusOut()
	{
		WidgetInput.FocusNextPrevious( this, true );
		if ( FocusIsInside ) WidgetInput.SetFocus( null, FocusChangeReason.Other );
	}

	/// <summary>
	/// It joined another window, along with everything in it: to the back of the queue, in the order they were in.
	/// </summary>
	void RenewFocusOrder()
	{
		var widgets = new List<Widget>();
		AddFocusOrder( widgets, includeWindows: true );
		widgets.Sort( static ( a, b ) => a._focusOrder.CompareTo( b._focusOrder ) );

		foreach ( var widget in widgets )
			widget._focusOrder = ++_lastFocusOrder;
	}

	void AddFocusOrder( List<Widget> widgets, bool includeWindows )
	{
		widgets.Add( this );

		foreach ( var child in _children )
		{
			if ( includeWindows || !child.IsWindow ) child.AddFocusOrder( widgets, includeWindows );
		}
	}

	/// <summary>
	/// The widget Tab goes to from the one that has the focus in this window, or null if there isn't another.
	/// </summary>
	internal Widget FindNextFocus( bool next )
	{
		var from = FocusChild ?? this;

		var widgets = new List<Widget>();
		AddFocusOrder( widgets, includeWindows: false );

		// Going forwards it's the first one after this, or failing that the first one. Backwards is the same upside down.
		var direction = next ? 1 : -1;
		Widget best = null;
		Widget first = null;

		foreach ( var widget in widgets )
		{
			if ( widget == from || !widget.TakesTabFocus ) continue;

			if ( first is null || (widget._focusOrder - first._focusOrder) * direction < 0 ) first = widget;
			if ( (widget._focusOrder - from._focusOrder) * direction < 0 ) continue;
			if ( best is null || (widget._focusOrder - best._focusOrder) * direction < 0 ) best = widget;
		}

		return best ?? first;
	}

	bool TakesTabFocus => IsValid && (FocusMode & FocusMode.Tab) != 0 && _focusProxy is null && Enabled && IsShownInWindow;

	/// <summary>
	/// Nothing between it and its window is hidden.
	/// </summary>
	bool IsShownInWindow
	{
		get
		{
			for ( var widget = this; !widget.IsWindow; widget = widget._parent )
			{
				if ( widget._hidden || widget._parent is null ) return false;
			}

			return true;
		}
	}

	/// <summary>
	/// Typing goes into this widget, so keys that type something aren't shortcuts.
	/// </summary>
	internal virtual bool IsTextInput => false;
}
