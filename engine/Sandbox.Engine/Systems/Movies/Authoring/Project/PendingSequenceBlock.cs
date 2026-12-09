using System.Threading;
using Sandbox.MovieMaker;

namespace Sandbox.MovieMaker;

#nullable enable

/// <summary>
/// Placeholder for a <see cref="ProjectSequenceBlock"/> whose movie is still being imported, like a capture waiting on
/// its cloud assets to download. Shown in the timeline as a progress bar, and never saved with the project.
/// Removing it cancels the import.
/// </summary>
[Expose]
public sealed class PendingSequenceBlock : IDynamicBlock
{
	private readonly CancellationTokenSource _cancellation = new();

	public MovieTimeRange TimeRange { get; }

	/// <summary>
	/// Name of the movie being imported.
	/// </summary>
	public string Title { get; }

	/// <summary>
	/// How far along the import is, from 0 to 1.
	/// </summary>
	public float Progress { get; private set; }

	/// <summary>
	/// What the import is currently doing.
	/// </summary>
	public string? Status { get; private set; }

	public CancellationToken CancellationToken => _cancellation.Token;
	public bool IsCancelled => _cancellation.IsCancellationRequested;

	public event Action<MovieTimeRange>? Changed;

	public PendingSequenceBlock( MovieTimeRange timeRange, string title )
	{
		TimeRange = timeRange;
		Title = title;
	}

	public void SetProgress( float progress, string? status = null )
	{
		Progress = Math.Clamp( progress, 0f, 1f );
		Status = status ?? Status;

		Changed?.Invoke( TimeRange );
	}

	public void Cancel()
	{
		if ( IsCancelled ) return;

		_cancellation.Cancel();
		Changed?.Invoke( TimeRange );
	}
}
