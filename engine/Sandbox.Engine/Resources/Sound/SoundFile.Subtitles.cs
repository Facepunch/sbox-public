namespace Sandbox;

public partial class SoundFile
{
	/// <summary>
	/// Name of the custom resource block holding the subtitle words in a compiled
	/// sound. Injected at compile time by the managed sound compiler from the
	/// subtitles authored in the sound editor (stored in the sound's .meta).
	/// </summary>
	internal const string SubtitleBlockName = "SUBT";

	/// <summary>
	/// Shared subtitle track, or null. Set by using the sound editor's timeline
	/// or on the main thread for runtime or mounted sounds.
	/// Use <see cref="SoundHandle.Subtitles"/> for per-playback changes.
	/// </summary>
	public SubtitleTrack Subtitles { get; set; }

	/// <summary>
	/// Read the subtitle track out of the sound's compiled file data. Called when
	/// the sound resource loads or reloads.
	/// </summary>
	void ReadSubtitles( ResourceLoadContext context )
	{
		var words = context.ReadJson<List<SubtitleTrack.Word>>( SubtitleBlockName );

		Subtitles = words is { Count: > 0 } ? new SubtitleTrack( words ) : null;
	}
}
