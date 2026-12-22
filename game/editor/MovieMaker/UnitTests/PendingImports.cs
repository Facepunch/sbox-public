using Sandbox.MovieMaker;
using System.Text.Json;

namespace Editor.MovieMaker.Test;

[TestClass]
public class PendingImports
{
	private static MovieTimeRange PendingTimeRange => (MovieTime.FromSeconds( 2 ), MovieTime.FromSeconds( 7 ));

	/// <summary>
	/// Progress is clamped, and the last status is kept if a new one isn't given.
	/// </summary>
	[TestMethod]
	public void ProgressIsClamped()
	{
		var block = new PendingSequenceBlock( PendingTimeRange, "Capture" );
		var changedCount = 0;

		block.Changed += _ => changedCount++;

		block.SetProgress( 1.5f, "Downloading" );

		Assert.AreEqual( 1f, block.Progress );
		Assert.AreEqual( "Downloading", block.Status );

		block.SetProgress( -1f );

		Assert.AreEqual( 0f, block.Progress );
		Assert.AreEqual( "Downloading", block.Status );
		Assert.AreEqual( 2, changedCount );
	}

	/// <summary>
	/// Cancelling cancels the import's token, and only notifies once.
	/// </summary>
	[TestMethod]
	public void CancelOnce()
	{
		var block = new PendingSequenceBlock( PendingTimeRange, "Capture" );
		var changedCount = 0;

		block.Changed += _ => changedCount++;

		block.Cancel();
		block.Cancel();

		Assert.IsTrue( block.IsCancelled );
		Assert.IsTrue( block.CancellationToken.IsCancellationRequested );
		Assert.AreEqual( 1, changedCount );
	}

	/// <summary>
	/// A sequence track holding only a pending import isn't empty, shows the pending block,
	/// and extends the project's duration to fit it.
	/// </summary>
	[TestMethod]
	public void PendingBlockShownInTrack()
	{
		var project = new MovieProject();
		var track = project.AddSequenceTrack( "Capture" );

		Assert.IsTrue( track.IsEmpty );
		Assert.AreEqual( MovieTime.Zero, project.Duration );

		var pending = new PendingSequenceBlock( PendingTimeRange, "Capture" );

		track.PendingBlock = pending;

		Assert.IsFalse( track.IsEmpty );
		Assert.IsTrue( track.IsPlaceholder );
		Assert.AreEqual( PendingTimeRange.End, project.Duration );
		CollectionAssert.Contains( ((IProjectBlockTrack)track).Blocks.ToArray(), pending );

		track.PendingBlock = null;

		Assert.IsTrue( track.IsEmpty );
		Assert.IsFalse( track.IsPlaceholder );
		Assert.AreEqual( MovieTime.Zero, project.Duration );
	}

	/// <summary>
	/// Sequence tracks that only exist to show a pending import aren't saved.
	/// </summary>
	[TestMethod]
	public void PlaceholderTrackNotSaved()
	{
		var project = new MovieProject();
		var track = project.AddSequenceTrack( "Capture" );

		track.PendingBlock = new PendingSequenceBlock( PendingTimeRange, "Capture" );

		var snapshot = project.Serialize();

		Assert.IsNull( snapshot["Tracks"]?[track.Id.ToString()] );
	}

	/// <summary>
	/// The saved duration doesn't include pending imports, even though the project's duration does.
	/// </summary>
	[TestMethod]
	public void PendingBlockNotInSavedDuration()
	{
		var project = new MovieProject();
		var track = project.AddSequenceTrack( "Capture" );

		track.PendingBlock = new PendingSequenceBlock( PendingTimeRange, "Capture" );

		Assert.AreEqual( PendingTimeRange.End, project.Duration );
		Assert.AreEqual( MovieTime.Zero, project.Serialize()["Duration"].Deserialize<MovieTime>( EditorJsonOptions ) );
	}
}
