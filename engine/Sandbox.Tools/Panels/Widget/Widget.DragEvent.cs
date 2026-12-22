using System;

namespace Editor;

public partial class Widget
{
	/// <summary>
	/// Information about a widget drag and drop event.
	/// </summary>
	public class DragEvent
	{
		internal Action<DropAction> setDropAction;

		/// <summary>
		/// Cursor position, local to this widget.
		/// </summary>
		public Vector2 LocalPosition { get; set; }

		/// <summary>
		/// The drag data.
		/// </summary>
		public DragData Data { get; internal set; }

		internal DropAction _action; // ignore default

		/// <summary>
		/// The keyboard modifier keys that were held down at the moment the event triggered.
		/// </summary>
		public KeyboardModifiers KeyboardModifiers { get; set; }

		/// <summary>
		/// Whether <c>Shift</c> key was being held down at the time of the event.
		/// </summary>
		public bool HasShift => KeyboardModifiers.Contains( KeyboardModifiers.Shift );

		/// <summary>
		/// Whether <c>Control</c> key was being held down at the time of the event.
		/// </summary>
		public bool HasCtrl => KeyboardModifiers.Contains( KeyboardModifiers.Ctrl );

		/// <summary>
		/// Whether <c>Alt</c> key was being held down at the time of the event.
		/// </summary>
		public bool HasAlt => KeyboardModifiers.Contains( KeyboardModifiers.Alt );

		/// <summary>
		/// Set this to what action will be (or was) performed.
		/// </summary>
		public DropAction Action
		{
			get => _action;
			set
			{
				_action = value;
				setDropAction?.Invoke( value );
			}
		}
	}
}
