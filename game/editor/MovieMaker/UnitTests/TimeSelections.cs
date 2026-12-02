using Sandbox.MovieMaker;

namespace Editor.MovieMaker.Test;

[TestClass]
public class TimeSelections
{
	/// <summary>
	/// Dragging overlapping handles without Shift moves them all, so a selection with no fade in
	/// keeps no fade in when its start moves.
	/// </summary>
	[TestMethod]
	public void MoveOverlappingHandlesTogether()
	{
		var selection = new TimeSelection( (MovieTime.FromSeconds( 2 ), MovieTime.FromSeconds( 4 )), InterpolationMode.Linear );
		var time = MovieTime.FromSeconds( 1 );

		var moved = selection.WithTimes( [time, time, null, null] );

		Assert.AreEqual( time, moved.TotalStart );
		Assert.AreEqual( time, moved.PeakStart );
		Assert.AreEqual( MovieTime.Zero, moved.FadeIn.Duration );
		Assert.AreEqual( selection.PeakEnd, moved.PeakEnd );
		Assert.AreEqual( selection.TotalEnd, moved.TotalEnd );
	}

	/// <summary>
	/// Holding Shift splits overlapping handles, moving only the outer one to create a fade.
	/// </summary>
	[TestMethod]
	public void SplitOverlappingHandles()
	{
		var selection = new TimeSelection( (MovieTime.FromSeconds( 2 ), MovieTime.FromSeconds( 4 )), InterpolationMode.Linear );
		var time = MovieTime.FromSeconds( 1 );

		var moved = selection.WithTimes( [time, null, null, null] );

		Assert.AreEqual( time, moved.TotalStart );
		Assert.AreEqual( selection.PeakStart, moved.PeakStart );
		Assert.AreEqual( MovieTime.FromSeconds( 1 ), moved.FadeIn.Duration );
	}

	/// <summary>
	/// Each of the four handle times must be given, even if null.
	/// </summary>
	[TestMethod]
	public void WithTimesNeedsFourItems()
	{
		var selection = new TimeSelection( (MovieTime.Zero, MovieTime.FromSeconds( 1 )), InterpolationMode.Linear );

		Assert.ThrowsException<ArgumentException>( () => selection.WithTimes( [null, null, null] ) );
	}
}
