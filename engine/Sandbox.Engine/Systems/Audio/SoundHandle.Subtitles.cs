namespace Sandbox;

public partial class SoundHandle
{
	/// <summary>
	/// The sound file this handle is playing, when we know it - sounds played from
	/// a <see cref="SoundFile"/> or a <see cref="SoundEvent"/> do, procedural
	/// streams don't.
	/// </summary>
	public SoundFile SoundFile { get; internal set; }

	/// <summary>
	/// Subtitles for this playback, including streams, timed from the sound's start.
	/// Set on the main thread; null restores the file's track, an empty track hides subtitles.
	/// Sample <see cref="SubtitleTrack.WordIndexAt"/> at <see cref="Time"/> to show the words as they're spoken, karaoke style
	/// </summary>
	public SubtitleTrack Subtitles
	{
		get => field ?? SoundFile?.Subtitles;
		set;
	}
}
