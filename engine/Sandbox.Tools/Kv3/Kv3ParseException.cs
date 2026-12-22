using System;

namespace Sandbox;

public sealed class Kv3ParseException : Exception
{
	public int Line { get; }
	public int Column { get; }
	public int Position { get; }

	public Kv3ParseException( string message, int line, int column, int position ) : base( $"{message} (line {line}, column {column})" )
	{
		Line = line;
		Column = column;
		Position = position;
	}
}
