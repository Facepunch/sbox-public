using Native;
using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// What the types that are still Qt's expect of the ones here, so that everything compiles while they're ported one at a
/// time. A widget here has no Qt widget, so making one of those fails. Gone once nothing uses it.
/// </summary>
public partial class Pixmap
{
	internal Native.QPixmap ptr => default;

	internal Pixmap( Native.QPixmap ptr ) => throw new NotSupportedException( "Qt pixmaps can't be read" );

	internal static Pixmap FromNative( Native.QPixmap ptr ) => null;
}

public partial class QObject
{
	internal static Dictionary<Native.QObject, QObject> AllObjects = new();

	internal Native.QObject _object;

	internal delegate void CallbackMethod( IntPtr qobj );

	/// <summary>
	/// A Qt object was made for this. Nothing here can use it.
	/// </summary>
	internal virtual void NativeInit( IntPtr ptr ) => throw new NotSupportedException( $"{GetType().Name} hasn't been ported to panels yet" );

	internal virtual void NativeShutdown() { }

	internal IntPtr Callback( Action cb )
	{
		CallbackMethod wrapped = _ => Guard.Run( cb, static x => x() );
		(_handles ??= new()).Add( wrapped );
		return Marshal.GetFunctionPointerForDelegate( wrapped );
	}

	List<CallbackMethod> _handles;

	internal static QObject FindOrCreate( Native.QObject obj ) => null;
}

public partial class Widget
{
	internal Native.QWidget _widget;

	internal Widget( IntPtr widget )
	{
		NativeInit( widget );
	}

	internal virtual void NativeDestroying() { }

	internal void SetFlag( Flag f, bool b ) { }
	internal bool HasFlag( Flag f ) => false;

	internal void Repaint() => Update();

	// Called by the generated bindings, which nothing here is registered with
	internal void InternalWheelEvent( QWheelEvent e ) { }
	internal bool InternalMouseReleaseEvent( QMouseEvent e ) => false;
	internal bool InternalMousePressEvent( QMouseEvent e ) => false;
	internal void InternalMouseMoveEvent( QMouseEvent e ) { }
	internal void InternalMouseEnterEvent( QMouseEvent e ) { }
	internal void InternalMouseLeaveEvent( QMouseEvent e ) { }
	internal void InternalContextMenuEvent( QContextMenuEvent e ) { }
	internal void InternalMouseDoubleClickEvent( QMouseEvent e ) { }
	internal void InternalKeyPressEvent( QKeyEvent e ) { }
	internal void InternalKeyReleaseEvent( QKeyEvent e ) { }
	internal void InternalShortcutOverrideEvent( QKeyEvent e ) { }
	internal void InternalFocusInEvent( FocusChangeReason reason ) { }
	internal void InternalFocusOutEvent( FocusChangeReason reason ) { }
	internal void InternalOnResizeEvent( QResizeEvent e ) { }
	internal void InternalOnMoveEvent( QMoveEvent e ) { }
	internal bool InternalPaintEvent( QPainter e, int flags ) => false;
	internal bool InternalCloseEvent( QEvent e ) => false;
	internal void InternalOnEvent( Native.EventType e ) { }
	internal bool InternalFocusNextPrevChild( bool next ) => false;
	internal Vector3 InternalSizeHint( int w, int h ) => default;
	internal Vector3 InternalMinimumSizeHint( int w, int h ) => default;
	internal bool InternalDragMoveEvent( QDragMoveEvent e ) => false;
	internal bool InternalDragLeaveEvent( QDragLeaveEvent e ) => false;
	internal bool InternalDropEvent( QDropEvent e ) => false;
	internal bool InternalDragEnterEvent( QDragEnterEvent e ) => false;
}

public partial class Option
{
	internal Native.QAction _action;

	internal void InternalTriggered() { }
	internal void InternalToggled( bool b ) { }
}

public partial class Frame
{
	internal Native.QFrame _frame;
}

public partial class BaseScrollWidget
{
	internal void InternalOnScrollChanged() { }
}

public ref partial struct KeyEvent
{
	internal KeyEvent( QKeyEvent e ) => throw new NotSupportedException();

	internal readonly QKeyEvent ptr => default;
}

public partial class Button
{
	internal void InternalOnPressed() { }
	internal void InternalOnReleased() { }
	internal void InternalOnClicked() { }
	internal void InternalOnToggled() { }
}

public partial class Checkbox
{
	internal void InternalOnPressed() { }
	internal void InternalOnReleased() { }
	internal void InternalOnClicked() { }
	internal void InternalOnToggled() { }
	internal void InternalOnStateChanged() { }
}

public partial class LineEdit
{
	internal void InternalTextChanged( string value ) { }
	internal void InternalTextEdited( string value ) { }
	internal void InternalReturnPressed() { }
	internal void InternalEditingFinished() { }
}

public partial class ComboBox
{
	internal void InternalTextChanged() { }
	internal void InternalIndexChanged() { }
}

public partial class TextEdit
{
	internal void InternalTextChanged() { }
}

internal enum TextInteractionFlags { }
internal enum LineWrapMode { }
internal enum QTextOptionWrapMode { }
internal enum QTextCursorSelectionType { }
