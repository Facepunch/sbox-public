using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.UI;
using System;
using System.Runtime.InteropServices;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

//
// Drags that start in one of our widgets. They have the mouse and keyboard until the button is let go, and only turn into
// one of the system's when they leave our windows with something another program could take.
//
internal static partial class WidgetInput
{
	const MouseButtons DragButtons = MouseButtons.Left | MouseButtons.Right;

	/// <summary>
	/// Hands a drag to the system until it's dropped: the window it's from, the files and the text. Null where only our
	/// own windows can be dropped on.
	/// </summary>
	internal static Func<Widget, string[], string, DropAction> DragOut { get; set; } = OperatingSystem.IsWindows() ? DragOutWithSystem : null;

	static Drag _drag;
	static bool _dragStarted;
	static DragImage _dragImage;

	// The window it started in, which has the mouse
	static Widget _dragWindow;

	// A window of panels with no widgets, being dragged over
	static PanelWindow _dragPanels;

	static Vector2 _dragPosition;
	static KeyboardModifiers _dragModifiers;
	static DropAction _dragAction;

	// What another program would be given. Null until somebody wants to know.
	static string[] _dragOutFiles;
	static bool _dragOutWanted;
	static bool _draggingOut;

	// It went out and came back: what one of our widgets did with it
	static DropAction? _dragOutAction;

	/// <summary>
	/// Whether the mouse is dragging something from one of our widgets.
	/// </summary>
	public static bool Dragging => _dragStarted;

	/// <summary>
	/// The cursor for the drag that's going on, or null if there's none.
	/// </summary>
	public static CursorShape? DragCursor => !_dragStarted || _draggingOut ? null : _dragAction switch
	{
		DropAction.Ignore => CursorShape.Forbidden,
		DropAction.Copy => CursorShape.DragCopy,
		DropAction.Link => CursorShape.DragLink,
		_ => CursorShape.Arrow
	};

	public static bool IsDragging( Drag drag ) => _drag == drag;

	/// <summary>
	/// Drag from the next frame on, as what's running may not have finished with it.
	/// </summary>
	public static void StartDrag( Drag drag )
	{
		if ( !drag.IsValid || _drag == drag ) return;

		if ( _drag is { } old ) CancelDrag( old );
		_drag = drag;
	}

	/// <summary>
	/// Stop, without dropping it.
	/// </summary>
	public static void CancelDrag( Drag drag )
	{
		if ( _drag != drag ) return;

		LeaveDragTarget();
		EndDrag( DropAction.Ignore );
	}

	static void ResetDrag()
	{
		_dragImage?.Destroy();
		_dragImage = null;
		_drag = null;
		_dragStarted = false;
		_dragWindow = null;
		_dragPanels = null;
		_dragAction = DropAction.Ignore;
		_dragOutFiles = null;
		_dragOutWanted = false;
		_draggingOut = false;
		_dragOutAction = null;
		DragData.Current = null;
	}

	static void FrameDrag()
	{
		if ( _drag is null ) return;

		if ( !_dragStarted )
		{
			BeginDrag();
			return;
		}

		if ( _draggingOut )
		{
			_dragImage?.Follow( Application.CursorPosition );
			return;
		}

		if ( _dragWindow?.Host?.Native is not WidgetWindow )
		{
			// The system took the window, and the mouse with it
			if ( WidgetHost.CreateWindow is not null ) CancelDrag( _drag );
			return;
		}

		// It can lose the mouse to something else, and then nobody says where it is or when it's let go

		if ( (Sdl.GetGlobalMouseState( out _, out _ ) & 0b101) == 0 ) DropDrag();
		else UpdateDrag();
	}

	static void BeginDrag()
	{
		_dragStarted = true;
		DragData.Current = _drag.Data;

		// Let go before it got going
		if ( (_pointer.Buttons & DragButtons) == 0 || _pointerWindow is null )
		{
			EndDrag( DropAction.Ignore );
			return;
		}

		_dragWindow = _pointerWindow;

		// The widget doesn't hear of the mouse again, but the window keeps it
		var buttons = _pointer.Buttons;
		ReleaseGrab();
		_pointer = _pointer with { Buttons = buttons };
		_dragWindow.Host?.Native?.CaptureMouse( true );
		SetHovered( null );

		if ( _drag.Image is { Width: > 0, Height: > 0 } image ) _dragImage = new DragImage( image );

		UpdateDrag( force: true );
	}

	/// <summary>
	/// The mouse or the modifiers changed: tell what's under it.
	/// </summary>
	static void UpdateDrag( bool force = false )
	{
		var position = DesktopPosition( _dragWindow );
		if ( !force && position == _dragPosition && _pointer.Modifiers == _dragModifiers ) return;

		_dragPosition = position;
		_dragModifiers = _pointer.Modifiers;

		var action = HoverDrag();
		if ( !_dragStarted ) return;

		_dragImage?.Follow( ScreenPositionOfDrag );

		if ( action == _dragAction && !force ) return;
		_dragAction = action;

		// The window it started in only sees to this while the mouse is over it
		SdlCursors.SetCursor( Cursors.GetName( DragCursor ?? CursorShape.Arrow, null, out var custom ), custom );
	}

	static Vector2 ScreenPositionOfDrag => _dragWindow?.Host?.Native is WidgetWindow ? ScreenUnits.ToUnits( _dragPosition ) : _dragPosition;

	static DropAction HoverDrag()
	{
		var window = DragWindowAt( out var position, out var panels );

		if ( panels != _dragPanels )
		{
			if ( _dragPanels is { IsOpen: true } old ) old.Surface.DragLeave();
			_dragPanels = panels;
			panels?.Surface.DragEnter( DragOutFiles, _drag.Data.Text );
		}

		if ( window is not null ) return DragMove( window, position, DragEvent( _drag.Data, _dragModifiers, ours: true ) );

		DragLeave();

		if ( panels is not null ) return FromPanels( panels.Surface.DragOver( position ) );

		if ( !_dragOutWanted && CanDragOut )
		{
			// The system keeps the thread until it's dropped, so not from in here
			_dragOutWanted = true;
			BlockingLoopPumper.PendingFunction += DragOutIfWanted;
		}

		return DropAction.Ignore;
	}

	/// <summary>
	/// The window of ours under the drag and where in it, in units. Or a window with only panels, and where in that, in
	/// pixels.
	/// </summary>
	static Widget DragWindowAt( out Vector2 position, out PanelWindow panels )
	{
		panels = null;
		position = default;

		if ( OperatingSystem.IsWindows() && _dragWindow?.Host?.Native is WidgetWindow )
		{
			var native = PanelWindowDesktop.WindowAt( _dragPosition, null );
			if ( native is null ) return null;

			position = PanelWindowDesktop.ToSurface( native, _dragPosition );
			if ( native is WidgetWindow widgets )
			{
				position /= widgets.Scale;
				return widgets.Widget;
			}

			panels = native;
			return null;
		}

		if ( WidgetHost.WindowAt( ScreenPositionOfDrag ) is not { } window ) return null;

		position = ScreenPositionOfDrag - window.Position;
		return window;
	}

	/// <summary>
	/// The button was let go.
	/// </summary>
	static void DropDrag()
	{
		UpdateDrag();
		if ( !_dragStarted ) return;

		// Nothing there wants it
		if ( _dragAction == DropAction.Ignore )
		{
			CancelDrag( _drag );
			return;
		}

		var window = DragWindowAt( out var position, out _ );
		var panels = _dragPanels;
		var e = DragEvent( _drag.Data, _dragModifiers, ours: true );

		// It's over before it's dropped: what it's dropped on can open a menu, or start another
		var drag = _drag;
		StopDragging();

		if ( window is not null ) drag.Result = Drop( window, position, e );
		else if ( panels is { IsOpen: true } ) drag.Result = FromPanels( panels.Surface.Drop( position ) );

		drag.Destroy();
		RefreshHover();
	}

	static void LeaveDragTarget()
	{
		DragLeave();
		if ( _dragPanels is { IsOpen: true } panels ) panels.Surface.DragLeave();
		_dragPanels = null;
	}

	static void EndDrag( DropAction result )
	{
		var drag = _drag;
		StopDragging();

		drag.Result = result;
		drag.Destroy();
		RefreshHover();
	}

	static void StopDragging()
	{
		var started = _dragStarted;
		var window = _dragWindow;
		ResetDrag();
		if ( !started ) return;

		window?.Host?.Native?.CaptureMouse( false );
		_pointer = _pointer with { Buttons = MouseButtons.None };
		Widget.CurrentlyPressedWidget = null;
	}

	/// <summary>
	/// A key went down or up while dragging. Only the modifiers and escape mean anything.
	/// </summary>
	static void DragKey( in KeyPress press, bool down )
	{
		_pointer = _pointer with { Modifiers = press.Modifiers };

		if ( down && press.Key == KeyCode.Escape && !_draggingOut ) CancelDrag( _drag );
		else if ( !_draggingOut ) UpdateDrag();
	}

	//
	// Other programs
	//

	static Widget.DragEvent DragEvent( DragData data, KeyboardModifiers modifiers, bool ours ) => new()
	{
		Data = data,
		KeyboardModifiers = modifiers,
		_action = ours ? DropAction.Move : ActionFor( modifiers )
	};

	/// <summary>
	/// The system is dragging something over a window: from another program, or ours on its way back.
	/// </summary>
	public static DropAction SystemDragMove( Widget window, Vector2 position, DragData data, KeyboardModifiers modifiers )
		=> DragMove( window, position, DragEvent( data, modifiers, ours: data == DragData.Current ) );

	/// <summary>
	/// The system dropped something on a window.
	/// </summary>
	public static DropAction SystemDrop( Widget window, Vector2 position, DragData data, KeyboardModifiers modifiers )
	{
		var action = SystemDragMove( window, position, data, modifiers );
		if ( action == DropAction.Ignore ) DragLeave();
		else action = Drop( window, position, DragEvent( data, modifiers, ours: data == DragData.Current ) );

		if ( _draggingOut ) _dragOutAction = action;
		return action;
	}

	/// <summary>
	/// What the system's drags do with these keys held.
	/// </summary>
	static DropAction ActionFor( KeyboardModifiers modifiers )
	{
		if ( modifiers.HasFlag( KeyboardModifiers.Alt ) || modifiers.HasFlag( KeyboardModifiers.Ctrl | KeyboardModifiers.Shift ) ) return DropAction.Link;
		return modifiers.HasFlag( KeyboardModifiers.Shift ) ? DropAction.Move : DropAction.Copy;
	}

	/// <summary>
	/// The keys held right now, whichever program they went to.
	/// </summary>
	public static KeyboardModifiers SystemModifiers
	{
		get
		{
			if ( !OperatingSystem.IsWindows() ) return Application.KeyboardModifiers;

			var modifiers = KeyboardModifiers.None;
			if ( GetAsyncKeyState( 0x10 ) < 0 ) modifiers |= KeyboardModifiers.Shift;
			if ( GetAsyncKeyState( 0x11 ) < 0 ) modifiers |= KeyboardModifiers.Ctrl;
			if ( GetAsyncKeyState( 0x12 ) < 0 ) modifiers |= KeyboardModifiers.Alt;
			return modifiers;
		}
	}

	[DllImport( "user32.dll" )]
	static extern short GetAsyncKeyState( int key );

	static DropAction FromPanels( Sandbox.UI.DropAction action ) => action switch
	{
		Sandbox.UI.DropAction.None => DropAction.Ignore,
		Sandbox.UI.DropAction.Move => DropAction.Move,
		_ => DropAction.Copy
	};

	static string[] DragOutFiles => _dragOutFiles ??= _drag.Data.FilesOnDisk();

	static bool CanDragOut => DragOut is not null && (DragOutFiles.Length > 0 || _drag.Data.Text.Length > 0);

	/// <summary>
	/// If the drag left our windows, let the system have it until it's dropped.
	/// </summary>
	public static void DragOutIfWanted()
	{
		if ( !_dragOutWanted ) return;
		_dragOutWanted = false;

		// It may be back by now
		if ( !_dragStarted || _draggingOut || DragWindowAt( out _, out var panels ) is not null || panels is not null ) return;

		var drag = _drag;
		var action = DropAction.Ignore;
		_draggingOut = true;

		_dragWindow.Host?.Native?.CaptureMouse( false );
		ManagedTools.HoldHeartbeat( true );

		try
		{
			action = DragOut( _dragWindow, DragOutFiles, drag.Data.Text );
		}
		finally
		{
			ManagedTools.HoldHeartbeat( false );
			if ( _drag == drag ) EndDrag( _dragOutAction ?? action );
		}
	}

	static DropAction DragOutWithSystem( Widget window, string[] files, string text )
	{
		if ( window.Host?.Native is not WidgetWindow native ) return DropAction.Ignore;

		return Sdl.BeginExternalDrag( native.Handle, string.Join( '\n', files ), text ) switch
		{
			1 => DropAction.Copy,
			2 => DropAction.Move,
			_ => DropAction.Ignore
		};
	}
}
