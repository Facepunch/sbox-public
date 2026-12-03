namespace Sandbox.UI;

/// <summary>
/// Every open panel window. The windows themselves belong to Sandbox.Tools; this is the engine's
/// end of them - what SDL events are matched against, and what the engine loop draws.
/// </summary>
internal static class PanelWindows
{
	static readonly List<IPanelWindow> all = new();

	internal static IReadOnlyList<IPanelWindow> All => all;

	/// <summary>
	/// The window whose panel has the mouse captured, so its cursor is hidden and pinned and
	/// motion arrives as deltas. Null when no panel window has a capture.
	/// </summary>
	internal static IPanelWindow CaptureWindow { get; set; }

	/// <summary>
	/// Mouse movement this frame while captured - what <see cref="Mouse.Delta"/> reads then.
	/// </summary>
	internal static Vector2 CaptureDelta { get; set; }

	/// <summary>
	/// Pinning the cursor warps it, and that warp arrives as the first delta.
	/// </summary>
	internal static bool SkipNextCaptureDelta { get; set; }

	/// <summary>
	/// The one cross-window drag receiving input, if any.
	/// </summary>
	internal static IPanelWindowDragSession DragSession { get; set; }

	static bool framingDragSession;

	internal static void Register( IPanelWindow window )
	{
		if ( all.Contains( window ) ) return;

		all.Add( window );
	}

	internal static void Unregister( IPanelWindow window )
	{
		PanelWindowInput.OnWindowClosed( window );
		all.Remove( window );
		DragSession?.OnWindowClosing( window );
	}

	/// <summary>
	/// Close every popup except <paramref name="except"/> and the popups it hangs off - a click in
	/// a submenu keeps its parents up. Popups are transient - a click that isn't on them, or the
	/// focus leaving the app, takes them down the way an OS menu goes.
	/// </summary>
	internal static void DismissPopups( IPanelWindow except = null )
	{
		for ( int i = all.Count - 1; i >= 0; i-- )
		{
			var window = all[i];
			if ( !window.IsPopup ) continue;
			if ( IsSelfOrAncestor( window, except ) ) continue;

			window.RequestClose();
		}
	}

	static bool IsSelfOrAncestor( IPanelWindow window, IPanelWindow of )
	{
		for ( var current = of; current is not null; current = current.Parent )
		{
			if ( current == window ) return true;
		}

		return false;
	}

	/// <summary>
	/// Where a key pressed in <paramref name="window"/> belongs. While a popup that takes input is
	/// open the keyboard is its - the way an open menu owns the arrow keys - whichever window the
	/// OS thinks is focused. The deepest one wins: a submenu over the menu it came from.
	/// </summary>
	internal static IPanelWindow KeyboardTarget( IPanelWindow window )
	{
		var target = window;
		var targetDepth = -1;

		foreach ( var popup in all )
		{
			if ( !popup.IsPopup || !popup.IsOpen || !popup.TakesKeyboardFocus ) continue;

			var depth = Depth( popup );
			if ( depth <= targetDepth ) continue;

			target = popup;
			targetDepth = depth;
		}

		return target;
	}

	static int Depth( IPanelWindow window )
	{
		int depth = 0;
		for ( var current = window.Parent; current is not null; current = current.Parent ) depth++;
		return depth;
	}

	/// <summary>
	/// Is the keyboard in one of our popups?
	/// </summary>
	internal static bool AnyPopupFocused()
	{
		for ( int i = 0; i < all.Count; i++ )
		{
			if ( all[i].IsPopup && all[i].IsFocused ) return true;
		}

		return false;
	}

	/// <summary>
	/// The window with this OS handle, if it's one of ours.
	/// </summary>
	internal static IPanelWindow Find( IntPtr handle )
	{
		for ( int i = 0; i < all.Count; i++ )
		{
			if ( all[i].Handle == handle ) return all[i];
		}

		return null;
	}

	/// <summary>
	/// The window the cursor is in. Mouse events belong to it rather than to whatever has keyboard
	/// focus - a popup menu never takes focus off its parent.
	/// </summary>
	internal static IPanelWindow Hovering
	{
		get
		{
			for ( int i = all.Count - 1; i >= 0; i-- )
			{
				if ( all[i].MouseInside ) return all[i];
			}

			return null;
		}
	}

	/// <summary>
	/// The cursor is here, in this window. The cursor is only ever in one window at a time, and a
	/// window it has left gets no further move events to tell it so.
	/// </summary>
	internal static void SetCursorPosition( IPanelWindow window, Vector2 position )
	{
		window.SetCursorPosition( position );

		if ( !window.MouseInside ) return;

		for ( int i = 0; i < all.Count; i++ )
		{
			if ( all[i] != window ) all[i].MouseInside = false;
		}
	}

	/// <summary>
	/// The bookkeeping every presented frame needs: borrowed render targets back in the pool,
	/// queued disposals run. The app loop does this once a frame - but frames drawn from resize
	/// events need it too, because during a drag the app loop is parked in the OS modal loop.
	/// Without it every resize event mints render targets at the new size and nothing ever
	/// recycles them, so a long drag gets slower the longer it goes on.
	/// </summary>
	internal static void FrameEnd()
	{
		// The game window's render thread may be drawing with borrowed targets
		Sandbox.BorealisVulkanRenderBackend.JoinRenderThread();
		RenderTarget.EndOfFrame();
		EngineLoop.DrainFrameEndDisposables();
	}

	/// <summary>
	/// Simulate and draw every open window. Returns whether anything was actually presented -
	/// false when every window is minimized, so the caller knows to sleep instead of spin.
	/// </summary>
	internal static bool FrameAll()
	{
		// Moving a native window can synchronously ask us to draw again.
		if ( !framingDragSession && DragSession is { } session )
		{
			framingDragSession = true;
			try
			{
				session.Frame();
			}
			catch ( Exception e )
			{
				Log.Warning( e, "Exception advancing a panel window drag" );
				try
				{
					session.Cancel();
				}
				catch ( Exception cancelException )
				{
					Log.Warning( cancelException, "Exception cancelling a panel window drag" );
				}
			}
			finally
			{
				framingDragSession = false;
			}
		}

		// Games have no panel windows to present.
		if ( all.Count == 0 )
			return false;

		var presented = false;

		// A window can close itself - or its popups - while it draws, so work from a copy
		foreach ( var window in all.ToArray() )
		{
			if ( !window.IsOpen ) continue;

			try
			{
				presented |= window.Frame();
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Exception drawing a panel window" );
			}
		}

		// Every window has read this frame's delta; the next frame's starts from nothing
		CaptureDelta = 0;

		return presented;
	}
}
