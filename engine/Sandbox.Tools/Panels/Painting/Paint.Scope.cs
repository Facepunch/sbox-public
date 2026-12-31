using System;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// Paint with a panel's painter, whose coordinates are the panel's pixels. Everything set while painting is put back
	/// when the returned scope is disposed, and the painter's own state too. Scopes are reused, so this doesn't allocate.
	/// </summary>
	/// <param name="painter">The painter to draw with, at the area's top left.</param>
	/// <param name="localRect">The area being painted, in widget units. Drawing is clipped to it.</param>
	/// <param name="flags">The state the area is drawn in.</param>
	/// <param name="scale">Pixels in one widget unit.</param>
	/// <param name="pen">The pen it starts with.</param>
	/// <param name="fades">Where to keep what fades while it's painted. Without it nothing does.</param>
	internal static IDisposable Begin( Painter painter, Rect localRect, StateFlag flags, float scale, Color pen, IFades fades = null )
	{
		ThreadSafe.AssertIsMainThread();

		var scope = PaintScope.Get();
		scope.Save( painter.ActiveContext, endsRecording: false );

		painter.Scale( scale );
		s = State.Default with { Flags = flags, LocalRect = localRect, DpiScale = scale, Pen = pen, BaseTransform = painter.Transform, Fades = fades };
		painter.Clip( Snap( localRect ) );
		return scope;
	}

	/// <summary>
	/// Paint part of what's being painted, such as an item in a graphics view, starting from a fresh pen, brush and font.
	/// The transform carries on, and <see cref="ResetTransform"/> still goes back to the widget's.
	/// </summary>
	internal static IDisposable BeginItem( Rect localRect, StateFlag flags )
	{
		var context = Canvas.ActiveContext;
		var scope = PaintScope.Get();
		scope.Save( context, endsRecording: false );

		s = State.Default with { Flags = flags, LocalRect = localRect, DpiScale = s.DpiScale, Pen = s.Pen, BaseTransform = s.BaseTransform };
		ApplyRenderMode();
		return scope;
	}

	/// <summary>
	/// Draw into a pixmap until the returned scope is disposed, on top of what it already holds.
	/// </summary>
	public static IDisposable ToPixmap( Pixmap pixmap )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( pixmap );

		var painter = pixmap.BeginPaint();
		var scope = new PaintScope( pooled: false );
		scope.Save( painter.ActiveContext, endsRecording: true );

		s = State.Default with { LocalRect = new Rect( 0, pixmap.Size ) };
		return scope;
	}

	/// <summary>
	/// Puts the paint state back as it was before painting began.
	/// </summary>
	sealed class PaintScope( bool pooled ) : IDisposable
	{
		static readonly Stack<PaintScope> pool = new();

		State _state;
		Painter.Context _previous;
		Painter.Context _context;
		Painter.State _drawing;
		bool _endsRecording;
		bool _active;

		public static PaintScope Get() => pool.TryPop( out var scope ) ? scope : new PaintScope( pooled: true );

		public void Save( Painter.Context context, bool endsRecording )
		{
			_state = s;
			_previous = Paint._context;
			_context = context;
			_drawing = context.State;
			_endsRecording = endsRecording;
			_active = true;
			Paint._context = context;
		}

		public void Dispose()
		{
			ThreadSafe.AssertIsMainThread();
			if ( !_active ) return;
			_active = false;

			var context = _context;
			s = _state;
			Paint._context = _previous;
			if ( context.IsActive && !_endsRecording ) context.State = _drawing;

			// Let go of the textures the states hold
			_state = default;
			_drawing = default;
			_context = null;
			_previous = null;
			if ( pooled ) pool.Push( this );

			if ( _endsRecording ) context.End();
		}
	}
}
