using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// What the sides docks go to mean.
/// </summary>
internal static class DockSides
{
	/// <summary>
	/// The sides docks can be pinned to, in the order saved layouts number them.
	/// </summary>
	public static readonly Side[] Pinned = [Side.TopAutoHideArea, Side.LeftAutoHideArea, Side.RightAutoHideArea, Side.BottomAutoHideArea];

	/// <summary>
	/// Whether it's one a dock is pinned to, out of the way until it's needed.
	/// </summary>
	public static bool IsPinned( this Side side ) => side >= Side.LeftAutoHideArea;

	/// <summary>
	/// Whether what's put on this side is beside the rest, not above or below it.
	/// </summary>
	public static bool IsSideways( this Side side ) => side is Side.LeftDockWidgetArea or Side.RightDockWidgetArea or Side.LeftAutoHideArea or Side.RightAutoHideArea;

	/// <summary>
	/// Whether what's put on this side goes after the rest.
	/// </summary>
	public static bool IsAfter( this Side side ) => side is not (Side.LeftDockWidgetArea or Side.TopDockWidgetArea);

	/// <summary>
	/// The side to pin to for an edge.
	/// </summary>
	public static Side ToPinned( this Side side ) => side switch
	{
		Side.LeftDockWidgetArea => Side.LeftAutoHideArea,
		Side.RightDockWidgetArea => Side.RightAutoHideArea,
		Side.TopDockWidgetArea => Side.TopAutoHideArea,
		Side.BottomDockWidgetArea => Side.BottomAutoHideArea,
		_ => side
	};

	/// <summary>
	/// The edge a pinned dock goes back to.
	/// </summary>
	public static Side ToUnpinned( this Side side ) => side switch
	{
		Side.LeftAutoHideArea => Side.LeftDockWidgetArea,
		Side.RightAutoHideArea => Side.RightDockWidgetArea,
		Side.TopAutoHideArea => Side.TopDockWidgetArea,
		Side.BottomAutoHideArea => Side.BottomDockWidgetArea,
		_ => side
	};
}
