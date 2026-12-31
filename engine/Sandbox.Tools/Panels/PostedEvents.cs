using System;

namespace Editor;

/// <summary>
/// Work widgets put off, so it's done once however many times it's asked for: laying out, showing children a layout
/// took in, and destroying. Done after each input event and before each frame is drawn.
/// </summary>
internal static class PostedEvents
{
	enum Kind : byte
	{
		Layout,
		Show,
		Refresh,
	}

	readonly record struct Entry( Widget Widget, Kind Kind );

	/// <summary>
	/// Laying out can ask for more laying out. Past this many rounds it's going in circles; the rest waits for next time.
	/// </summary>
	const int MaxRounds = 32;

	static List<Entry> _queue = new();
	static List<Entry> _running = new();
	static readonly List<QObject> _destroy = new();

	static bool _flushing;
	static int _dispatching;

	/// <summary>
	/// Whether there's nothing to do.
	/// </summary>
	public static bool IsEmpty => _queue.Count == 0 && _destroy.Count == 0;

	/// <summary>
	/// Lay out a widget's children. The caller keeps from asking twice.
	/// </summary>
	public static void Layout( Widget widget ) => _queue.Add( new Entry( widget, Kind.Layout ) );

	/// <summary>
	/// Show a widget, unless somebody hides it first.
	/// </summary>
	public static void Show( Widget widget ) => _queue.Add( new Entry( widget, Kind.Show ) );

	/// <summary>
	/// Let a widget catch up with changes to what it draws. The caller keeps from asking twice.
	/// </summary>
	public static void Refresh( Widget widget ) => _queue.Add( new Entry( widget, Kind.Refresh ) );

	public static void Destroy( QObject target ) => _destroy.Add( target );

	/// <summary>
	/// Widgets' code is running until this is disposed, so nothing can be destroyed under it.
	/// </summary>
	public static DispatchScope Dispatch()
	{
		_dispatching++;
		return default;
	}

	public readonly ref struct DispatchScope
	{
		public void Dispose() => _dispatching--;
	}

	/// <summary>
	/// Do everything that's waiting.
	/// </summary>
	public static void Flush()
	{
		ThreadSafe.AssertIsMainThread();

		if ( _flushing || IsEmpty ) return;
		_flushing = true;

		try
		{
			RunQueue();

			// Only when no widget's code is on the stack: a menu run from an event handler can get us here
			if ( _dispatching > 0 ) return;

			// Destroying one can destroy more
			for ( var i = 0; i < _destroy.Count; i++ )
				_destroy[i].DestroyNow();

			_destroy.Clear();
			RunQueue();
		}
		finally
		{
			_flushing = false;
		}
	}

	static void RunQueue()
	{
		for ( var round = 0; round < MaxRounds && _queue.Count > 0; round++ )
		{
			(_queue, _running) = (_running, _queue);

			foreach ( var entry in _running )
			{
				switch ( entry.Kind )
				{
					case Kind.Layout: entry.Widget.RunRequestedLayout(); break;
					case Kind.Show: entry.Widget.RunShowLater(); break;
					case Kind.Refresh: entry.Widget.RunRefresh(); break;
				}
			}

			_running.Clear();
		}
	}
}
