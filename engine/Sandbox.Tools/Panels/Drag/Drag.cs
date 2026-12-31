using System;

namespace Editor;

/// <summary>
/// Used to tell the user what kind of action will happen during a drag and drop event on mouse release.
/// In Windows, these actions will also display text near cursor to let the user know what will happen if they release their mouse button.
/// </summary>
public enum DropAction
{
	/// <summary>
	/// The data will be copied.
	/// </summary>
	Copy = 0x1,

	/// <summary>
	/// The data will be moved.
	/// </summary>
	Move = 0x2,

	/// <summary>
	/// The data will be linked.
	/// </summary>
	Link = 0x4,

	/// <summary>
	/// Ignore this drop action.
	/// </summary>
	Ignore = 0x0
}

/// <summary>
/// Drags something from a widget to wherever the mouse button is let go. It's valid until then.
/// </summary>
public class Drag : QObject
{
	public DragData Data { get; private set; }

	/// <summary>
	/// Shown next to the cursor.
	/// </summary>
	internal Pixmap Image { get; private set; }

	/// <summary>
	/// What was done with it, once it has been dropped.
	/// </summary>
	internal DropAction Result { get; set; }

	public Drag( QObject parent )
	{
		Initialize();
		Data = new DragData();
	}

	public Drag( GraphicsMouseEvent e ) : this( (QObject)null )
	{
	}

	public void SetImage( Pixmap image )
	{
		Image = image;
	}

	/// <summary>
	/// Drag, and wait for it to be dropped. The editor keeps running meanwhile.
	/// </summary>
	public DropAction ExecuteBlocking()
	{
		WidgetInput.StartDrag( this );
		NestedLoop.RunWhile( () => WidgetInput.IsDragging( this ), WidgetInput.DragOutIfWanted );
		return Result;
	}

	/// <summary>
	/// Start dragging once whatever is running has finished.
	/// </summary>
	public void Execute() => WidgetInput.StartDrag( this );

	internal override void OnDestroyingLater()
	{
		WidgetInput.CancelDrag( this );
		Data.Destroy();
	}
}
