using Editor;
using System;
using System.Collections.Generic;

namespace EditorTests;

/// <summary>
/// The console output's lines (<see cref="ConsoleLines"/>): a repeat of the last line only counts until the line is written
/// again, and each output keeps its own lines, so clearing one or opening a second never leaves another rewriting a line
/// that isn't there.
/// </summary>
[TestClass]
public class ConsoleLinesTests
{
	static LogEvent Line( string message, string logger = "test" ) => new() { Message = message, Logger = logger, Level = LogLevel.Info };

	[TestMethod]
	public void RepeatsCountUntilTheLineIsWrittenAgain()
	{
		var lines = new ConsoleLines( 10 );
		lines.Add( Line( "a" ) );
		Assert.IsFalse( lines.RepeatPending );

		Assert.IsTrue( lines.Repeat( Line( "a" ) ) );
		Assert.IsTrue( lines.Repeat( Line( "a" ) ) );
		Assert.IsTrue( lines.RepeatPending );
		Assert.AreEqual( 1, lines.Count );
		Assert.AreEqual( 0, lines[0].Repeats, "the line shown is as it was written until it's written again" );

		Assert.IsFalse( lines.Repeat( Line( "b" ) ), "a different line isn't a repeat" );

		Assert.IsTrue( lines.TakeRepeat( out var taken ) );
		Assert.AreEqual( "a", taken.Message );
		Assert.AreEqual( 2, taken.Repeats );
		Assert.AreEqual( 0, lines.Count, "taken off to be written again" );
		Assert.IsFalse( lines.TakeRepeat( out _ ), "once" );
	}

	/// <summary>
	/// A repeat waiting to be shown doesn't take the shown line's place: a link in the shown text (an argument) still finds
	/// the event that text was written from, until the line is written again with the latest.
	/// </summary>
	[TestMethod]
	public void APendingRepeatLeavesTheShownLinesEvent()
	{
		var lines = new ConsoleLines( 10 );
		var first = Line( "a" ) with { Exception = new InvalidOperationException( "first" ) };
		var second = Line( "a" ) with { Exception = new InvalidOperationException( "second" ) };
		lines.Add( first );
		Assert.IsTrue( lines.Repeat( second ) );

		Assert.AreSame( first.Exception, lines[0].Exception, "the shown line's event" );
		Assert.IsTrue( lines.TakeRepeat( out var taken ) );
		Assert.AreSame( second.Exception, taken.Exception, "written again with the latest" );
		Assert.AreEqual( 1, taken.Repeats );
	}

	/// <summary>
	/// A filter's rebuild counts repeats as live lines do: one message from two loggers stays two lines (each with its own
	/// stack), a logger's run of one message is one line with its count.
	/// </summary>
	[TestMethod]
	public void RebuildingCountsRepeatsAsLiveLinesDo()
	{
		var shown = ConsoleLines.Coalesce( [Line( "ready", "one" ), Line( "ready", "two" ), Line( "ready", "two" ), Line( "ready", "two" )] );
		Assert.AreEqual( 2, shown.Count, "two loggers' lines stay apart" );
		Assert.AreEqual( "one", shown[0].Logger );
		Assert.AreEqual( 0, shown[0].Repeats );
		Assert.AreEqual( "two", shown[1].Logger );
		Assert.AreEqual( 2, shown[1].Repeats );

		// And live, the same
		var lines = new ConsoleLines( 10 );
		lines.Add( Line( "ready", "one" ) );
		Assert.IsFalse( lines.Repeat( Line( "ready", "two" ) ) );
	}

	/// <summary>
	/// The console's output keeps its lines per instance (a second console, or one cleared, has its own): its lines field
	/// isn't static. The output itself is a Qt widget, which can't be made here.
	/// </summary>
	[TestMethod]
	public void TheConsoleOutputsLinesAreItsOwn()
	{
		var output = typeof( ConsoleWidget ).GetNestedType( "ConsoleOutput", System.Reflection.BindingFlags.NonPublic );
		Assert.IsNotNull( output );
		var field = output.GetField( "Events", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static );
		Assert.IsNotNull( field, "its lines" );
		Assert.IsFalse( field.IsStatic, "per output, not shared" );
		Assert.AreEqual( typeof( ConsoleLines ), field.FieldType );
	}

	/// <summary>The text an output shows, a line each, as its Qt document would hold them.</summary>
	sealed class Text : IConsoleText
	{
		public readonly List<string> Lines = [];

		public void Rewrite( int block, LogEvent e )
		{
			Assert.AreEqual( Lines.Count - 1, block, "the last line's block" );
			Lines.RemoveAt( block );
			Lines.Add( $"{e.Message} x{e.Repeats + 1}" );
		}

		public void Write( string html ) => Lines.Add( html );
	}

	/// <summary>
	/// Two outputs: a repeat pending in the first, the second cleared, then a command echoed in the first before the count
	/// was due. The first shows the counted line, then the command; the second shows nothing.
	/// </summary>
	[TestMethod]
	public void ACommandFollowsTheCountedLineInItsOwnOutput()
	{
		var first = new ConsoleLines( 10 );
		var second = new ConsoleLines( 10 );
		var firstText = new Text();
		var secondText = new Text();

		first.Append( Line( "a" ), "a", firstText );
		Assert.IsTrue( first.Repeat( Line( "a" ) ) );
		Assert.IsTrue( first.Repeat( Line( "a" ) ) );
		Assert.AreEqual( 0, second.Count );
		second.Clear();

		Assert.IsTrue( first.Append( Line( "> status", "command" ), "> status", firstText ), "the pending count written first" );
		CollectionAssert.AreEqual( new[] { "a x3", "> status" }, firstText.Lines );
		Assert.AreEqual( 2, first.Count );
		Assert.AreEqual( 2, first[0].Repeats, "the counted line's event is the shown one" );
		Assert.AreEqual( "> status", first[1].Message );
		Assert.IsFalse( first.RepeatPending );

		Assert.AreEqual( 0, second.Count );
		Assert.AreEqual( 0, secondText.Lines.Count );
	}

	/// <summary>
	/// Two call sites logging the same message from the same logger (different stacks) are two lines, live and in a filter's
	/// rebuild; a repeat of the second counts on the second.
	/// </summary>
	[TestMethod]
	public void LinesFromTwoCallSitesStayApart()
	{
		static LogEvent At( string stack ) => Line( "ready" ) with { Stack = stack };
		var events = new[] { At( "first site" ), At( "second site" ), At( "second site" ) };

		var shown = ConsoleLines.Coalesce( events );
		Assert.AreEqual( 2, shown.Count );
		Assert.AreEqual( 0, shown[0].Repeats );
		Assert.AreEqual( 1, shown[1].Repeats );
		Assert.AreEqual( "first site", shown[0].Stack );

		var lines = new ConsoleLines( 10 );
		lines.Add( events[0] );
		Assert.IsFalse( lines.Repeat( events[1] ), "another call site is a line of its own" );
		lines.Add( events[1] );
		Assert.IsTrue( lines.Repeat( events[2] ) );
		Assert.IsTrue( lines.TakeRepeat( out var taken ) );
		Assert.AreEqual( 1, taken.Repeats );
		Assert.AreEqual( "first site", lines[0].Stack );
	}

	[TestMethod]
	public void ClearingDropsThePendingRepeat()
	{
		var lines = new ConsoleLines( 10 );
		lines.Add( Line( "a" ) );
		lines.Repeat( Line( "a" ) );
		lines.Clear();

		Assert.IsFalse( lines.RepeatPending );
		Assert.IsFalse( lines.TakeRepeat( out _ ) );
		Assert.IsFalse( lines.Repeat( Line( "a" ) ), "nothing to repeat" );
	}

	[TestMethod]
	public void EachOutputHasItsOwnLines()
	{
		var first = new ConsoleLines( 10 );
		var second = new ConsoleLines( 10 );
		first.Add( Line( "a" ) );
		first.Repeat( Line( "a" ) );

		// A second console (a dock opened again) clears and fills its own: the first still rewrites its own last line
		second.Clear();
		second.Add( Line( "b" ) );

		Assert.IsTrue( first.TakeRepeat( out var taken ) );
		Assert.AreEqual( "a", taken.Message );
		Assert.AreEqual( 1, second.Count );
		Assert.IsFalse( second.RepeatPending );
	}

	[TestMethod]
	public void KeepsTheMostShown()
	{
		var lines = new ConsoleLines( 3 );
		for ( var i = 0; i < 5; i++ ) lines.Add( Line( $"{i}" ) );
		Assert.AreEqual( 3, lines.Count );
		Assert.AreEqual( "2", lines[0].Message );
		Assert.AreEqual( "4", lines[2].Message );
	}
}
