using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// Draws widgets, with Qt's drawing model on top of <see cref="Painter"/>: a pen and a brush kept apart, whole pixel lines
/// unless antialiased, and fonts sized in points. Drawing works inside a widget's OnPaint or <see cref="ToPixmap"/>;
/// fonts, measuring and eliding work anywhere on the main thread.
/// </summary>
public static partial class Paint
{
	/// <summary>
	/// Everything the static properties set. Copied out and back by <see cref="PaintScope"/>.
	/// </summary>
	struct State
	{
		public StateFlag Flags;
		public IFades Fades;
		public Rect LocalRect;
		public float DpiScale;
		public Matrix BaseTransform;
		public Color Pen;
		public float PenSize;
		public PenStyle PenStyle;
		public Brush Brush;
		public FontInfo Font;
		public RenderMode RenderMode;
		public bool Antialiasing;
		public bool TextAliased;
		public bool BilinearFiltering;

		public static State Default => new()
		{
			DpiScale = 1,
			BaseTransform = Matrix.Identity,
			Pen = Color.Black,
			PenStyle = PenStyle.Solid,
			Font = FontInfo.Default,
			RenderMode = RenderMode.Normal,
		};
	}

	static State s = State.Default;
	static Painter.Context _context;

	/// <summary>
	/// The painter being drawn with. Throws outside a paint pass, where there's nothing to draw on.
	/// </summary>
	static Painter Canvas
	{
		get
		{
			ThreadSafe.AssertIsMainThread();
			if ( _context is null ) throw new InvalidOperationException( "Paint can only draw inside OnPaint or Paint.ToPixmap." );
			return _context.Painter;
		}
	}

	/// <summary>
	/// The area being painted, starting at zero: the widget's or the pixmap's.
	/// </summary>
	public static Rect LocalRect
	{
		get => s.LocalRect;
		set => s.LocalRect = value;
	}

	/// <summary>
	/// Smooth edges, and place lines exactly. Otherwise edges and lines land on whole pixels. Off when a widget starts painting.
	/// </summary>
	public static bool Antialiasing
	{
		set => s.Antialiasing = value;
	}

	/// <summary>
	/// Smooth the edges of text. On when a widget starts painting.
	/// </summary>
	public static bool TextAntialiasing
	{
		set => s.TextAliased = !value;
	}

	/// <summary>
	/// Blend between an image's pixels when it's drawn at another size. Off when a widget starts painting.
	/// </summary>
	public static bool BilinearFiltering
	{
		set => s.BilinearFiltering = value;
	}

	/// <summary>
	/// How drawing combines with what's under it. Multiply only affects rectangles and circles filled
	/// with a colour. Plus works for everything. The other modes need more than <see cref="Painter"/> can blend, and draw as Normal.
	/// </summary>
	public static RenderMode RenderMode
	{
		set
		{
			s.RenderMode = value;
			if ( _context is not null ) ApplyRenderMode();
		}
	}

	static void ApplyRenderMode()
	{
		var painter = Canvas;
		painter.BlendMode = s.RenderMode switch
		{
			RenderMode.Plus => BlendMode.Lighten, // Named for CSS, but it adds
			_ => BlendMode.Normal
		};
	}

	/// <summary>
	/// Move the drawing origin.
	/// </summary>
	public static void Translate( Vector2 tx ) => Canvas.Translate( tx );

	/// <summary>
	/// Scale drawing around the origin.
	/// </summary>
	public static void Scale( float x, float y ) => Canvas.Scale( x, y );

	/// <summary>
	/// Rotate drawing around the origin, in clockwise degrees.
	/// </summary>
	public static void Rotate( float scale ) => Canvas.Rotate( scale );

	/// <summary>
	/// Rotate drawing around a point, in clockwise degrees.
	/// </summary>
	public static void Rotate( float scale, Vector2 center )
	{
		Translate( center );
		Rotate( scale );
		Translate( -center );
	}

	/// <summary>
	/// Undo every <see cref="Translate"/>, <see cref="Scale"/> and <see cref="Rotate(float)"/> since painting began.
	/// </summary>
	public static void ResetTransform()
	{
		var painter = Canvas;
		painter.Transform = s.BaseTransform;
	}

	/// <summary>
	/// The thing being drawn is selected.
	/// </summary>
	public static bool HasSelected => s.Flags.Contains( StateFlag.Selected );

	/// <summary>
	/// The mouse is over the thing being drawn.
	/// </summary>
	public static bool HasMouseOver => s.Flags.Contains( StateFlag.MouseOver );

	/// <summary>
	/// The thing being drawn is held down by the mouse.
	/// </summary>
	public static bool HasPressed => s.Flags.Contains( StateFlag.Sunken );

	/// <summary>
	/// The thing being drawn has keyboard focus.
	/// </summary>
	public static bool HasFocus => s.Flags.Contains( StateFlag.HasFocus );

	/// <summary>
	/// The thing being drawn is enabled.
	/// </summary>
	public static bool HasEnabled => s.Flags.Contains( StateFlag.Enabled );

	/// <summary>
	/// Replace the state flags, to draw something other than the widget being painted.
	/// </summary>
	public static void SetFlags( bool selected, bool mouseOver, bool pressed, bool focused, bool enabled )
	{
		s.Flags = 0;
		if ( selected ) s.Flags |= StateFlag.Selected;
		if ( mouseOver ) s.Flags |= StateFlag.MouseOver;
		if ( pressed ) s.Flags |= StateFlag.Sunken;
		if ( focused ) s.Flags |= StateFlag.HasFocus;
		if ( enabled ) s.Flags |= StateFlag.Enabled;
	}
}
