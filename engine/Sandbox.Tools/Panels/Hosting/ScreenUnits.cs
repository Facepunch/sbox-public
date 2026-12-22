using Sandbox.Engine;
using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// A display, in UI units.
/// </summary>
/// <param name="Desktop">Where it is on the desktop, in the system's coordinates.</param>
/// <param name="DesktopWorkArea">The same, without the taskbar.</param>
/// <param name="Scale">Desktop coordinates in a unit.</param>
internal sealed record ScreenInfo( Rect Desktop, Rect DesktopWorkArea, float Scale )
{
	public Rect Bounds => new( Desktop.Position, Desktop.Size / Scale );
	public Rect WorkArea => new( ToUnits( DesktopWorkArea.Position ), DesktopWorkArea.Size / Scale );

	public Vector2 ToUnits( Vector2 desktop ) => Desktop.Position + (desktop - Desktop.Position) / Scale;
	public Vector2 ToDesktop( Vector2 units ) => Desktop.Position + (units - Desktop.Position) * Scale;
}

/// <summary>
/// The one place that knows how the desktop's coordinates relate to UI units. Displays can be scaled differently, so there
/// is no single factor: each keeps its top left corner where it is, and what's on it is scaled from there.
/// </summary>
internal static class ScreenUnits
{
	static readonly List<ScreenInfo> _screens = new();
	static RealTimeSince _sinceRead = float.MaxValue;

	/// <summary>
	/// Displays to use in place of the real ones, for tests.
	/// </summary>
	internal static IReadOnlyList<ScreenInfo> Override { get; set; }

	/// <summary>
	/// The displays, the primary one first.
	/// </summary>
	public static IReadOnlyList<ScreenInfo> Screens
	{
		get
		{
			if ( Override is { } screens ) return screens;

			// They hardly ever change, and this is asked for every widget that wants its scale
			if ( _screens.Count == 0 || _sinceRead > 1 ) Read();
			return _screens;
		}
	}

	static void Read()
	{
		_sinceRead = 0;
		_screens.Clear();

		foreach ( var display in Displays() )
		{
			var scale = Sdl.GetDisplayContentScale( display );
			var screen = new ScreenInfo( DesktopDisplay.GetBounds( display ), DesktopDisplay.GetBounds( display, usable: true ), scale > 0 ? scale : 1 );

			if ( display == DesktopDisplay.Primary ) _screens.Insert( 0, screen );
			else _screens.Add( screen );
		}

		if ( _screens.Count == 0 ) _screens.Add( new ScreenInfo( new Rect( 0, 0, 1920, 1080 ), new Rect( 0, 0, 1920, 1080 ), 1 ) );
	}

	static unsafe uint[] Displays()
	{
		var displays = Sdl.GetDisplays( out var count );
		if ( displays == 0 ) return [];

		var ids = new ReadOnlySpan<uint>( (void*)displays, count ).ToArray();
		Sdl.Free( displays );
		return ids;
	}

	/// <summary>
	/// The display most of a widget's window is on, or would be. The primary one if it isn't on any.
	/// </summary>
	public static ScreenInfo ScreenAt( Widget widget )
	{
		var window = widget.GetWindow();
		return ScreenContaining( new Rect( window.Position, window.Size ).Center ) ?? ScreenContaining( window.Position ) ?? Screens[0];
	}

	/// <summary>
	/// The display with a position on it, or null.
	/// </summary>
	public static ScreenInfo ScreenContaining( Vector2 position )
	{
		foreach ( var screen in Screens )
		{
			if ( screen.Bounds.IsInside( position ) ) return screen;
		}

		return null;
	}

	/// <summary>
	/// The display with a desktop position on it, or the nearest.
	/// </summary>
	public static ScreenInfo ScreenAtDesktop( Vector2 desktop )
	{
		ScreenInfo best = null;
		var bestDistance = float.MaxValue;

		foreach ( var screen in Screens )
		{
			if ( screen.Desktop.IsInside( desktop ) ) return screen;

			var distance = desktop.Distance( screen.Desktop.ClosestPoint( desktop ) );
			if ( distance >= bestDistance ) continue;
			best = screen;
			bestDistance = distance;
		}

		return best;
	}

	/// <summary>
	/// Where a position on the desktop is in UI units.
	/// </summary>
	public static Vector2 ToUnits( Vector2 desktop ) => ScreenAtDesktop( desktop ).ToUnits( desktop );

	/// <summary>
	/// Where a position in UI units is on the desktop.
	/// </summary>
	public static Vector2 ToDesktop( Vector2 units ) => (ScreenContaining( units ) ?? Screens[0]).ToDesktop( units );
}
