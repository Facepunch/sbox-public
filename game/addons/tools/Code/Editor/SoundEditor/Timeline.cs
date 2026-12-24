using Sandbox.UI.Construct;
using UI = Sandbox.UI;
using Word = Sandbox.SubtitleTrack.Word;

namespace Editor.SoundEditor;

/// <summary>Playback and the two authored tracks. Only edited tracks replace their metadata.</summary>
internal sealed class Timeline : Panel
{
	private readonly UI.Button play, restart;
	private readonly UI.Label clock;
	private readonly TimelineView view;
	private SoundHandle handle;
	private string sound;
	private bool playing, repeat, scrubbing;
	private bool wordsChanged, framesChanged;

	internal List<VisemeFrame> Frames { get; private set; }
	internal List<Word> Words { get; private set; }
	internal short[] Samples { get; private set; }
	internal float Duration { get; private set; }
	internal float Time { get; private set; }

	internal Timeline( Asset asset )
	{
		AddClass( "asset-column" );
		Frames = asset.MetaData.Get<List<VisemeFrame>>( "visemes" ) ?? [];
		Words = asset.MetaData.Get<List<Word>>( "subtitles" ) ?? [];
		var bar = AddChild<UI.Toolbar>();
		restart = bar.AddButton( "", "skip_previous", () => Play( true ) );
		restart.Tooltip = "Play from the start (Ctrl+Space)";
		play = bar.AddButton( "", "play_arrow", () => Play( false ) );
		play.Tooltip = "Play or pause (Space)";
		restart.Disabled = play.Disabled = true;
		bar.AddToggle( "", "repeat", false, value => repeat = value ).Tooltip = "Repeat playback";
		bar.AddSpacer();
		clock = bar.Add.Label( "0.000 s" );
		var scroll = Add.Panel( "sound-scroll" );
		view = scroll.AddChild( new TimelineView( this ) );
	}

	internal void SetSamples( short[] samples, float duration, string path )
	{
		Stop();
		Samples = samples;
		Duration = duration;
		sound = path;
		Time = Time.Clamp( 0, duration );
		restart.Disabled = play.Disabled = duration <= 0;
		view.Resize();
		UpdateClock();
	}

	internal void Play( bool fromStart )
	{
		if ( Duration <= 0 ) return;
		if ( playing && !fromStart ) { Stop(); return; }
		if ( fromStart || Time >= Duration ) Time = 0;
		PlayAtCursor();
		playing = true;
		play.Icon = "pause";
	}

	private void PlayAtCursor()
	{
		handle?.Stop( 0 );
		handle = EditorUtility.PlaySound( sound, Time );
	}

	internal void Stop()
	{
		handle?.Stop( 0 );
		handle = null;
		playing = scrubbing = false;
		if ( play.IsValid() ) play.Icon = "play_arrow";
	}

	internal void Scrub( float time )
	{
		if ( playing ) Stop();
		Time = time.Clamp( 0, Duration );
		scrubbing = Duration > 0;
		UpdateClock();
	}

	internal void UpdatePlayback()
	{
		if ( scrubbing )
		{
			PlayAtCursor();
			scrubbing = false;
			return;
		}
		if ( !playing )
		{
			if ( handle != null ) Stop();
			return;
		}

		Time += RealTime.Delta;
		if ( Time >= Duration )
		{
			Time = repeat ? Time % Duration : 0;
			if ( repeat ) PlayAtCursor();
			else Stop();
		}
		UpdateClock();
		view.CenterCursor();
	}

	private void UpdateClock() => clock.Text = $"{Time:0.000} / {Duration:0.000} s";

	internal void SetVisemes( List<VisemeFrame> frames )
	{
		view.ClearSelection();
		Frames = frames;
		framesChanged = true;
	}

	internal void EditTranscript()
	{
		if ( Duration <= 0 ) return;
		var initial = string.Join( " ", Words.Select( x => x.Text ) );
		AssetDialog.Ask( this, "Set Subtitles", "Enter the transcript. Drag words on the timeline to fine-tune their timing.", initial, "Generate", text =>
		{
			view.ClearSelection();
			Words = SubtitleGenerator.Generate( text, Duration, Frames );
			wordsChanged = true;
		} );
	}

	internal void TrackChanged( bool word )
	{
		if ( word ) wordsChanged = true;
		else framesChanged = true;
	}

	internal void Save( Asset asset )
	{
		if ( framesChanged ) asset.MetaData.Set( "visemes", Frames.Count == 0 ? null : Frames );
		if ( wordsChanged ) asset.MetaData.Set( "subtitles", Words.Count == 0 ? null : Words );
		framesChanged = wordsChanged = false;
	}
}
