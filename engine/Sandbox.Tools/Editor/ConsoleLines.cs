namespace Editor;

/// <summary>
/// The text a console output shows its lines in, a block each (<see cref="ConsoleLines"/>): the Qt document, or a test's.
/// </summary>
internal interface IConsoleText
{
	/// <summary>Remove the block at <paramref name="block"/> (the last) and write <paramref name="e"/>'s line, with its count, at the end.</summary>
	void Rewrite( int block, LogEvent e );

	/// <summary>Write a new line at the end.</summary>
	void Write( string html );
}

/// <summary>
/// A console output's lines, one <see cref="LogEvent"/> per text block, and the repeats of its last line its text doesn't
/// show yet. Each output has its own: a second console, or one cleared, never rewrites another's line.
/// </summary>
internal sealed class ConsoleLines
{
	readonly List<LogEvent> events;
	readonly int max;

	public ConsoleLines( int max )
	{
		this.max = max;
		events = new( max + 1 );
	}

	public int Count => events.Count;

	public LogEvent this[int index] => events[index];

	/// <summary>
	/// The last line's latest repeat while its text doesn't show it yet (<see cref="TakeRepeat"/>). Kept apart from the line
	/// shown: a link in the shown text is the shown event's (its arguments), until the line is written again with this one.
	/// </summary>
	LogEvent? pending;

	/// <summary>Whether the last line has repeats its text doesn't show yet (<see cref="TakeRepeat"/>).</summary>
	public bool RepeatPending => pending is not null;

	/// <summary>Whether <paramref name="e"/> repeats <paramref name="line"/>: the same message, logger and stack.</summary>
	public static bool SameLine( LogEvent line, LogEvent e ) => line.Message == e.Message && line.Logger == e.Logger && line.Stack == e.Stack;

	/// <summary>
	/// Events as the lines they show as: each run of repeats (<see cref="SameLine"/>, as a live line counts them) one line
	/// with its count, the latest of them. What a filter's rebuild shows.
	/// </summary>
	public static List<LogEvent> Coalesce( IEnumerable<LogEvent> events )
	{
		var lines = new List<LogEvent>();
		foreach ( var ev in events )
		{
			var line = ev;
			if ( lines.Count > 0 && SameLine( lines[^1], ev ) )
			{
				line.Repeats = lines[^1].Repeats + 1;
				lines.RemoveAt( lines.Count - 1 );
			}

			lines.Add( line );
		}

		return lines;
	}

	public void Clear()
	{
		events.Clear();
		pending = null;
	}

	/// <summary>Add a line, dropping the oldest past the most shown (as the text drops its first block).</summary>
	public void Add( LogEvent e )
	{
		events.Add( e );
		if ( events.Count > max ) events.RemoveAt( 0 );
	}

	/// <summary>
	/// Count <paramref name="e"/> against the last line when it repeats it (<see cref="SameLine"/>): true when it did, and
	/// the line's text is then behind its count (<see cref="RepeatPending"/>). The line shown keeps its own event meanwhile.
	/// </summary>
	public bool Repeat( LogEvent e )
	{
		if ( events.Count == 0 ) return false;
		var last = pending ?? events[^1];
		if ( !SameLine( last, e ) ) return false;

		e.Repeats = last.Repeats + 1;
		pending = e;
		return true;
	}

	/// <summary>
	/// Write the last line again with its pending repeats (<see cref="IConsoleText.Rewrite"/>): true when it had some.
	/// </summary>
	public bool Flush( IConsoleText text )
	{
		if ( !TakeRepeat( out var repeat ) ) return false;
		text.Rewrite( events.Count, repeat );
		Add( repeat );
		return true;
	}

	/// <summary>
	/// Add a line, written as <paramref name="html"/>, after writing the last one again with any repeats its text doesn't
	/// show yet, so the count is in place before what follows (a command echoed, the next distinct line): true when it had
	/// some.
	/// </summary>
	public bool Append( LogEvent e, string html, IConsoleText text )
	{
		var flushed = Flush( text );
		text.Write( html );
		Add( e );
		return flushed;
	}

	/// <summary>
	/// Take off the last line to write again with its count, when its text is behind it: the caller removes its block (the
	/// one at <see cref="Count"/> after this) and adds the latest repeat, which <paramref name="e"/> is, in its place. False
	/// when nothing is pending or there are no lines.
	/// </summary>
	public bool TakeRepeat( out LogEvent e )
	{
		e = default;
		if ( pending is not { } latest ) return false;
		pending = null;
		if ( events.Count == 0 ) return false;

		e = latest;
		events.RemoveAt( events.Count - 1 );
		return true;
	}
}
