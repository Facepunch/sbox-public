using Editor;
using System;

namespace EditorTests.Widgets;

/// <summary>
/// The system's side of a window, which keeps to the limits it was given.
/// </summary>
internal class LimitedWindow : IWidgetWindow
{
	LayoutSize _min, _max;

	public LayoutRect Geometry
	{
		get;
		set => field = new LayoutRect( value.X, value.Y, Math.Clamp( value.Width, _min.Width, _max.Width ), Math.Clamp( value.Height, _min.Height, _max.Height ) );
	}

	public float Scale => 1;
	public string Title { set { } }
	public float Opacity { set { } }
	public WidgetWindowState State { get; set; }
	public bool HasAppeared => true;
	public bool IsFocused { get; set; }

	public void SetSizeLimits( LayoutSize min, LayoutSize max ) => (_min, _max) = (min, max);
	public void UpdateIcon() { }
	public void Show( bool activate ) { }
	public void Hide() { }
	public void Activate() { }
	public void CaptureMouse( bool capture ) { }
	public void Raise() { }
	public void Lower() { }
	public void Dispose() { }
}
