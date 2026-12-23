using Sandbox.UI;
using UI = Sandbox.UI;
using Sandbox.Animation;

namespace Editor.AnimGraph;

internal sealed class RecorderToolbar : UI.Toolbar
{
	private readonly Window _window;
	private readonly UI.Button _recordButton, _clearButton, _stepBackwardButton, _playButton, _stopButton, _stepForwardButton, _loopButton, _speed;
	private readonly UI.SliderControl _timeline;
	private readonly List<GraphRecording.UpdateInfo> _frames = [];
	private readonly List<float> _frameTimes = [];
	private float _playbackSpeed = 1;

	private bool _wasPaused;
	private bool _reviewActive;
	private bool _playing;
	private bool _loop;
	private (bool Valid, bool Recording, bool Reviewing, bool Playing, int Count, int Current)? _lastState;
	private float _playbackAccumulator;

	private SceneModel Model => _window.PreviewModel;
	public RecorderToolbar( Window window, UI.Toolbar playback )
	{
		_window = window;
		AcceptsFocus = true;
		_recordButton = playback.AddButton( "", "fiber_manual_record", ToggleRecording );
		_recordButton.Style.FontColor = GraphColors.Red;
		_clearButton = AddButton( "", "delete", Clear );
		_clearButton.Tooltip = "Clear recording";
		AddSeparator();
		_stepBackwardButton = AddButton( "", "skip_previous", StepBackward );
		_stepBackwardButton.Tooltip = "Previous update (Left)";
		_playButton = AddButton( "", "play_arrow", TogglePlayback );
		_stopButton = AddButton( "", "stop", StopReview );
		_stopButton.Tooltip = "Stop review";
		_stepForwardButton = AddButton( "", "skip_next", StepForward );
		_stepForwardButton.Tooltip = "Next update (Right)";
		_loopButton = AddToggle( "", "repeat", false, value => _loop = value );
		_loopButton.Tooltip = "Loop playback";

		var speeds = new UI.Menu();
		_speed = AddMenu( "1x", null, speeds );
		_speed.Tooltip = "Playback speed";
		foreach ( var speed in new[] { 0.25f, 0.5f, 1f, 2f, 4f } )
			speeds.AddOption( $"{speed}x", () => { _playbackSpeed = speed; _speed.Text = $"{speed}x"; } );

		_timeline = AddChild( new UI.SliderControl( 0, 1 ) { OnValueChanged = value => Seek( (int)MathF.Round( value ) ) } );
		_timeline.Style.FlexGrow = 1;
		_timeline.Style.MinWidth = 40;
		Refresh();
	}

	private void ToggleRecording()
	{
		var model = Model;
		if ( !model.IsValid() || model.Animation.Recording.IsPlaybackActive )
			return;

		if ( model.Animation.Recording.IsRecording )
		{
			model.Animation.Recording.Stop();
		}
		else
		{
			_frames.Clear();
			_frameTimes.Clear();
			_playing = false;
			model.Animation.Recording.Start();
		}

		Refresh();
	}

	private bool StartReview()
	{
		var model = Model;
		if ( !model.IsValid() || model.Animation.Recording.IsRecording || !model.Animation.Recording.HasData )
			return false;

		if ( model.Animation.Recording.IsPlaybackActive )
			return true;

		_wasPaused = _window.IsPreviewPaused;
		if ( !model.Animation.Recording.StartPlayback() )
			return false;

		_window.SetRecordingReviewMode( true, true );
		_reviewActive = true;
		_playbackAccumulator = 0f;
		if ( ApplyRecordedUpdate( 0 ) )
			return true;

		StopReview();
		return false;
	}

	private void StopReview()
	{
		var model = Model;
		if ( !_reviewActive && (!model.IsValid() || !model.Animation.Recording.IsPlaybackActive) )
			return;

		_playing = false;
		_playbackAccumulator = 0f;
		if ( model.IsValid() && model.Animation.Recording.IsPlaybackActive )
			model.Animation.Recording.StopPlayback();

		if ( _reviewActive )
		{
			_window.SetRecordingReviewMode( false, _wasPaused );
			_reviewActive = false;
		}

		Refresh();
	}

	private void TogglePlayback()
	{
		var model = Model;
		if ( !model.IsValid() || model.Animation.Recording.IsRecording )
			return;

		if ( !model.Animation.Recording.IsPlaybackActive && !StartReview() )
			return;

		if ( model.Animation.Recording.CurrentIndex >= model.Animation.Recording.Count - 1 )
			ApplyRecordedUpdate( 0 );

		_playing = !_playing;
		_playbackAccumulator = 0f;
		Refresh();
	}

	private void Seek( int updateIndex )
	{
		if ( !StartReview() )
			return;

		_playing = false;
		_playbackAccumulator = 0f;
		ApplyRecordedUpdate( updateIndex );
	}

	private void JumpToStart() => Seek( 0 );

	private void JumpToEnd()
	{
		var count = Model.IsValid() ? Model.Animation.Recording.Count : 0;
		if ( count > 0 )
			Seek( count - 1 );
	}

	private void StepBackward()
	{
		var current = Model.IsValid() ? Model.Animation.Recording.CurrentIndex : 0;
		Seek( Math.Max( 0, current - 1 ) );
	}

	private void StepForward()
	{
		var model = Model;
		var count = model.IsValid() ? model.Animation.Recording.Count : 0;
		if ( count > 0 )
			Seek( Math.Min( count - 1, model.Animation.Recording.CurrentIndex + 1 ) );
	}

	private bool ApplyRecordedUpdate( int updateIndex, bool refresh = true )
	{
		if ( !_window.ApplyRecordedUpdate( updateIndex ) )
			return false;

		if ( refresh )
			Refresh();

		return true;
	}

	internal void Clear()
	{
		var model = Model;
		if ( !model.IsValid() )
		{
			if ( _reviewActive )
				StopReview();

			return;
		}

		if ( model.Animation.Recording.IsRecording )
			model.Animation.Recording.Stop();

		if ( model.Animation.Recording.IsPlaybackActive )
			StopReview();

		model.Animation.Recording.Clear();
		_frames.Clear();
		_frameTimes.Clear();
		_playing = false;
		_playbackAccumulator = 0f;
		Refresh();
	}

	private void RefreshRecordedFrames( SceneModel model, int count )
	{
		if ( count < _frames.Count )
		{
			_frames.Clear();
			_frameTimes.Clear();
		}

		var elapsed = _frameTimes.Count > 0 ? _frameTimes[^1] : 0f;
		for ( var i = _frames.Count; i < count; i++ )
		{
			if ( !model.Animation.Recording.TryGetUpdate( i, out var info ) )
				break;

			_frames.Add( info );
			elapsed += info.DeltaTime;
			_frameTimes.Add( elapsed );
		}
	}

	private void AdvancePlayback()
	{
		var model = Model;
		if ( !_playing || !model.IsValid() || !model.Animation.Recording.IsPlaybackActive )
			return;

		var count = model.Animation.Recording.Count;
		if ( count <= 1 )
		{
			_playing = false;
			return;
		}

		_playbackAccumulator += RealTime.Delta * _playbackSpeed;
		var current = model.Animation.Recording.CurrentIndex;

		while ( current < count - 1 )
		{
			var next = current + 1;
			var frameDuration = next < _frames.Count ? _frames[next].DeltaTime : 0f;
			if ( frameDuration > 0f && _playbackAccumulator < frameDuration )
				break;

			_playbackAccumulator = Math.Max( 0f, _playbackAccumulator - frameDuration );
			if ( !ApplyRecordedUpdate( next, refresh: false ) )
			{
				_playing = false;
				return;
			}

			current = next;
		}

		if ( current < count - 1 )
			return;

		if ( _loop )
		{
			_playbackAccumulator = 0f;
			ApplyRecordedUpdate( 0, refresh: false );
			return;
		}

		_playing = false;
		_playbackAccumulator = 0f;
	}

	private void Refresh()
	{
		var model = Model;
		var valid = model.IsValid();
		var recording = valid && model.Animation.Recording.IsRecording;
		var reviewing = valid && model.Animation.Recording.IsPlaybackActive;
		var hasRecording = valid && model.Animation.Recording.HasData;
		var canReview = hasRecording && !recording;
		var count = valid ? model.Animation.Recording.Count : 0;
		var current = reviewing ? model.Animation.Recording.CurrentIndex : 0;

		var state = (valid, recording, reviewing, _playing, count, current);
		if ( _lastState == state ) return;
		_lastState = state;

		if ( valid )
			RefreshRecordedFrames( model, count );

		Style.Display = canReview ? DisplayMode.Flex : DisplayMode.None;
		_recordButton.Disabled = !valid || reviewing;
		_recordButton.Active = recording;
		_recordButton.Icon = recording ? "stop" : "fiber_manual_record";
		_recordButton.Tooltip = recording ? "Stop recording" : "Record live graph";
		_clearButton.Disabled = !canReview || reviewing;

		_stepBackwardButton.Disabled = !canReview || (reviewing && current == 0);
		_playButton.Disabled = !canReview;
		_playButton.Active = _playing;
		_playButton.Icon = _playing ? "pause" : "play_arrow";
		_playButton.Tooltip = _playing ? "Pause recording (Space)" : "Play recording (Space)";
		_stopButton.Disabled = !reviewing;
		_stepForwardButton.Disabled = !canReview || (reviewing && current >= count - 1);
		_loopButton.Disabled = !canReview;
		_speed.Disabled = !canReview;

		_timeline.Style.PointerEvents = canReview ? PointerEvents.All : PointerEvents.None;
		_timeline.Style.Opacity = canReview ? 1 : 0.4f;
		_timeline.Max = Math.Max( 1, count - 1 );
		_timeline.Value = current;

		var elapsed = current >= 0 && current < _frameTimes.Count ? _frameTimes[current] : 0f;
		var duration = _frameTimes.Count > 0 ? _frameTimes[^1] : 0f;

		string infoText;
		if ( recording )
			infoText = $"Recording · {count} updates";
		else if ( reviewing && current >= 0 && current < _frames.Count )
			infoText = RecordedUpdateText( current, count, _frames[current] );
		else if ( hasRecording )
			infoText = $"{count} recorded updates";
		else
			infoText = valid ? "No recording" : "No preview model";
		Tooltip = infoText;
		_timeline.Tooltip = $"{FormatTime( elapsed )} / {FormatTime( duration )}\n{infoText}";
	}

	private static string RecordedUpdateText( int current, int count, GraphRecording.UpdateInfo info )
		=> info.Kind switch
		{
			GraphRecording.UpdateKind.Reset => $"Graph Reset: {current + 1} / {count} · Init Sync Time: {FormatSyncTime( info.EndEvent, info.EndPercentage )}",
			GraphRecording.UpdateKind.FullState or GraphRecording.UpdateKind.TimeStep => $"Update {current + 1} / {count} · {info.DeltaTime * 1000f:0.00} ms",
			GraphRecording.UpdateKind.ExternalGraphChanged => "External Graphs Changed",
			_ => "Unknown"
		};

	private static string FormatSyncTime( int eventIndex, float percentage ) => $"{eventIndex}:{percentage:0.000}";

	private static string FormatTime( float seconds )
	{
		var time = TimeSpan.FromSeconds( Math.Max( 0f, seconds ) );
		return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		switch ( e.Button )
		{
			case "space": TogglePlayback(); break;
			case "left": StepBackward(); break;
			case "right": StepForward(); break;
			case "home": JumpToStart(); break;
			case "end": JumpToEnd(); break;
			default:
				base.OnButtonTyped( e );
				return;
		}

		e.StopPropagation = true;
	}

	public void UpdateRecording()
	{
		AdvancePlayback();
		Refresh();
	}
}
