using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;

namespace Sandbox.UI;

//
// Input. PanelWindowInput hands us what the OS sent for this window - see
// Systems/UI/Surface/PanelWindowInput.cs.
//
internal partial class SurfaceWindow
{
	Vector2 _mousePosition;
	bool _mouseInside;
	string _cursor;

	/// <summary>
	/// How far from the edge of a borderless window counts as a resize handle, in the same units
	/// the UI is authored in - it grows with the display scale so the grab stays the same size.
	/// </summary>
	public float ResizeBorder { get; set; } = 6.0f;

	bool IPanelWindow.MouseInside
	{
		get => _mouseInside;
		set
		{
			var left = _mouseInside && !value;
			_mouseInside = value;
			if ( left ) Surface?.InputHandler?.MouseLeft();
		}
	}

	void IPanelWindow.SetCursorPosition( Vector2 position )
	{
		// The window under it keeps its hover
		if ( IgnoresInput ) return;

		_mousePosition = position;
		_mouseInside = position.x >= 0 && position.y >= 0 && position.x < Surface.Size.x && position.y < Surface.Size.y;
		Surface.InputHandler?.MouseMoved( position );
	}

	Vector2 IPanelWindow.ToSurface( Vector2 windowPosition ) => WindowToPixels( windowPosition );

	/// <summary>
	/// The cursor is one that was made for this window. Without it a name only means the system's cursor, as a game can
	/// make cursors by the same names.
	/// </summary>
	internal bool HasCustomCursor { get; set; }

	void ApplyCursorShape()
	{
		// The cursor follows the mouse, not the keyboard - it changes over an unfocused
		// window too. MouseInside keeps two windows from fighting over it
		if ( !Surface.MouseInside || Surface.InputHandler is { OwnsCursor: true } ) return;

		Sandbox.Engine.SdlCursors.SetCursor( _cursor, HasCustomCursor );
	}

	/// <summary>
	/// Ask the OS to pick a folder, starting at <paramref name="defaultPath"/>. Null when the
	/// user cancels or the dialog fails. Call on the main thread. Any pending dialog is joined,
	/// including requests from other windows or for a different dialog kind.
	/// </summary>
	public System.Threading.Tasks.Task<string> PickFolder( string defaultPath = null )
		=> PanelWindowDialogs.PickFolder( Handle, defaultPath );

	/// <summary>
	/// Ask the OS for a file to open. The filter is name and extension list pairs, like
	/// "Scene files|scene;prefab|All files|*". Null on cancellation or error. Call on the main thread.
	/// Joins any pending dialog, including another window or dialog kind.
	/// </summary>
	public System.Threading.Tasks.Task<string> PickOpenFile( string defaultPath = null, string filters = null )
		=> PanelWindowDialogs.PickOpenFile( Handle, defaultPath, filters );

	/// <summary>
	/// Ask the OS for one or more files to open. Filters as in <see cref="PickOpenFile"/>. Null on
	/// cancellation or error. Call on the main thread. Joins any pending dialog, including another window or dialog kind.
	/// </summary>
	public System.Threading.Tasks.Task<string[]> PickOpenFiles( string defaultPath = null, string filters = null )
		=> PanelWindowDialogs.PickOpenFiles( Handle, defaultPath, filters );

	/// <summary>
	/// Ask the OS where to save a file. <paramref name="defaultPath"/> can end in a suggested
	/// file name. Filters as in <see cref="PickOpenFile"/>. Null on cancellation or error. Call on the main thread.
	/// Joins any pending dialog, including another window or dialog kind.
	/// </summary>
	public System.Threading.Tasks.Task<string> PickSaveFile( string defaultPath = null, string filters = null )
		=> PanelWindowDialogs.PickSaveFile( Handle, defaultPath, filters );

	Sdl.HitTestResult IPanelWindow.HitTest( Vector2 position ) => HitTest( position );

	internal Sdl.HitTestResult HitTest( Vector2 position )
	{
		var size = Surface.Size;
		if ( size.x < 1 || size.y < 1 ) return Sdl.HitTestResult.Normal;
		if ( Surface.InputHandler is { IsBlocked: true } ) return Sdl.HitTestResult.Normal;

		if ( !IsMaximized )
		{
			var border = ResizeBorder * Surface.DpiScale;

			var left = position.x <= border;
			var right = position.x >= size.x - border;
			var top = position.y <= border;
			var bottom = position.y >= size.y - border;

			if ( top && left ) return Sdl.HitTestResult.ResizeTopLeft;
			if ( top && right ) return Sdl.HitTestResult.ResizeTopRight;
			if ( bottom && left ) return Sdl.HitTestResult.ResizeBottomLeft;
			if ( bottom && right ) return Sdl.HitTestResult.ResizeBottomRight;
			if ( left ) return Sdl.HitTestResult.ResizeLeft;
			if ( right ) return Sdl.HitTestResult.ResizeRight;
			if ( top ) return Sdl.HitTestResult.ResizeTop;
			if ( bottom ) return Sdl.HitTestResult.ResizeBottom;
		}

		// The deepest panel at the cursor that says either way. Looking for the classes rather than
		// walking up from whatever happens to be on top means a decorative overlay - a centred
		// title, say - can't turn a button underneath it into a drag handle.
		var panel = Surface.FindPanelAt( position, x => x.HasClass( "window-drag" ) || x.HasClass( "window-nodrag" ) );

		if ( panel is null ) return Sdl.HitTestResult.Normal;

		return panel.HasClass( "window-nodrag" ) ? Sdl.HitTestResult.Normal : Sdl.HitTestResult.Draggable;
	}
}
