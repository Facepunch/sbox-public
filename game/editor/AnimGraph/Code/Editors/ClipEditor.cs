using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// An animation clip playing on the graph's preview model, with its own transport.
/// </summary>
internal class ClipEditor : ModelViewport
{
	private readonly ClipPreview _preview = new();
	private readonly UI.Toolbar _transport;
	private readonly UI.Button _playButton;
	private readonly UI.SliderControl _scrubber;
	private readonly UI.Label _timeLabel, _durationLabel, _hint;

	private Model _model;
	private string _animation;
	private bool _loop = true;
	private float _speed = 1f;

	private bool _rebuild = true;
	private bool _scrubbing;
	private bool _resumeAfterScrub;
	private Model _previewModel;
	private string _previewAnimation;
	private bool _previewLoop;
	private float _previewSpeed;
	private Transform[] _skeletonPose;
	private IReadOnlyList<Skeleton.Bone> _skeletonBones;
	private float _sampledPosition = -1f;

	protected virtual bool AllowSkeletonPreview => false;
	public float PlaybackPosition => _preview.TimeNormalized;
	public bool IsPlaying
	{
		get => _playButton.Active;
		set => SetPlaying( value );
	}

	/// <summary>
	/// Where playback has got to, so a timeline alongside can line up with the pose on screen.
	/// </summary>
	public Action<float> PlayheadMoved { get; set; }

	protected virtual string NoModelHint => "Pick a model to preview this animation on.";
	protected virtual string NoAnimationHint => "Select an animation to preview it.";

	/// <summary>
	/// The graph whose preview settings - body groups, skin, attachments - the model is dressed
	/// with. Null outside the graph, where there are none.
	/// </summary>
	protected virtual Data PreviewSettings => null;

	public ClipEditor( string sceneName ) : base( sceneName )
	{
		// Root motion is what the treadmill under the model is already showing
		new PreviewOptions( this, AllowSkeletonPreview ? "clip-asset" : "clip",
			PreviewOption.All & ~PreviewOption.RootMotion, AllowSkeletonPreview ).Build();

		_hint = AddChild<UI.Label>();
		_hint.Style.TextAlign = TextAlign.Center;

		_transport = AddChild<UI.Toolbar>();
		_transport.AddButton( "", "first_page", Restart ).Tooltip = "Go to start";
		_transport.AddButton( "", "skip_previous", () => StepFrame( -1 ) ).Tooltip = "Previous frame";
		_playButton = _transport.AddToggle( "", "pause", true, OnPlayToggled );
		_playButton.Tooltip = "Play or pause";
		_transport.AddButton( "", "skip_next", () => StepFrame( 1 ) ).Tooltip = "Next frame";
		_transport.AddButton( "", "last_page", GoToEnd ).Tooltip = "Go to end";

		_timeLabel = _transport.AddChild<UI.Label>();
		_scrubber = _transport.AddChild( new Scrubber( this ) );
		_scrubber.Style.FlexGrow = 1;
		_durationLabel = _transport.AddChild<UI.Label>();
	}

	private sealed class Scrubber : UI.SliderControl
	{
		private readonly ClipEditor _editor;

		internal Scrubber( ClipEditor editor ) : base( 0, 1, 0 )
		{
			_editor = editor;
			Tooltip = "Animation timeline";
			OnValueChanged = value => editor._preview.TimeNormalized = value;
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			_editor.BeginScrub();
			base.OnMouseDown( e );
		}

		protected override void OnMouseUp( MousePanelEvent e )
		{
			base.OnMouseUp( e );
			_editor.EndScrub();
		}
	}

	/// <summary>
	/// What to play, and what to play it on. Rebuilding the preview is only worth doing when the
	/// model or the clip actually changed, so looping and speed are picked up on their own.
	/// </summary>
	public void SetSource( Model model, string animation, bool loop = true, float speed = 1f )
	{
		if ( _model != model || _animation != animation )
			_rebuild = true;

		_model = model;
		_animation = animation;
		_loop = loop;
		_speed = speed;
	}

	protected void QueueRebuild() => _rebuild = true;

	internal Panel MoveTransportTo( Panel parent )
	{
		_scrubber.Style.Display = _timeLabel.Style.Display = _durationLabel.Style.Display = DisplayMode.None;
		_transport.Parent = parent;
		return _transport;
	}

	/// <summary>
	/// Jump playback to a point in the clip, as a fraction of it. Pauses, since something else is
	/// driving the time now.
	/// </summary>
	public void ScrubTo( float normalized )
	{
		if ( !float.IsFinite( normalized ) )
			throw new ArgumentOutOfRangeException( nameof( normalized ) );

		if ( _rebuild )
			Rebuild();

		SetPlaying( false );
		_preview.TimeNormalized = normalized.Clamp( 0f, 1f );
	}

	private void Rebuild()
	{
		_rebuild = false;

		_previewModel = _model;
		_previewAnimation = _animation;
		_previewLoop = _loop;
		_previewSpeed = _speed;

		SetModel( _model );
		SetSkeleton( AllowSkeletonPreview && _model is null && !string.IsNullOrWhiteSpace( _animation ) ? Clip.Load( _animation )?.Skeleton : null );
		_skeletonBones = null;
		_skeletonPose = null;

		if ( !Renderer.IsValid() && PreviewSkeleton is null )
		{
			_preview.Clear();
			_hint.Text = NoModelHint;
			_hint.Style.Display = DisplayMode.Flex;
			SetTransportEnabled( false );
			return;
		}

		if ( string.IsNullOrWhiteSpace( _animation ) )
		{
			_preview.Clear();
			_hint.Text = NoAnimationHint;
			_hint.Style.Display = DisplayMode.Flex;
			SetTransportEnabled( false );
			return;
		}

		_preview.Looping = _loop;
		_preview.PlaybackRate = _speed;
		_preview.Play( Renderer, _animation );
		_preview.TimeNormalized = 0f;

		if ( _preview.FrameCount == 0 )
		{
			_hint.Text = "This animation isn't compiled for the target skeleton.";
			_hint.Style.Display = DisplayMode.Flex;
			SetTransportEnabled( false );
			return;
		}

		_hint.Style.Display = DisplayMode.None;
		SetTransportEnabled( _preview.FrameCount > 1 );
		SetPlaying( _playButton.Active );
	}

	/// <summary>
	/// Pick up whatever this editor plays from before the frame is drawn.
	/// </summary>
	protected virtual void OnPreFrame()
	{
	}

	protected override void OnScenePreFrame()
	{
		OnPreFrame();

		if ( _rebuild || _previewModel != _model || _previewAnimation != _animation )
			Rebuild();
		else
			UpdatePlaybackSettings();

		ApplyPreviewSettings( PreviewSettings );

		if ( _playButton.Active && !_scrubbing )
			_preview.Advance( RealTime.Delta );

		if ( PreviewSkeleton is { } skeleton && _preview.Clip is { } clip )
		{
			if ( !ReferenceEquals( _skeletonBones, skeleton.Bones ) )
			{
				_skeletonBones = skeleton.Bones;
				_skeletonPose = _skeletonBones.Select( bone => bone.Transform ).ToArray();
				_sampledPosition = -1f;
			}

			var problem = !clip.IsBound ? "Waiting for the clip's skeleton to load."
				: clip.TrackCount < _skeletonBones.Count ? "Recompile this clip against its current skeleton."
				: null;
			_hint.Text = problem ?? "";
			_hint.Style.Display = problem is not null ? DisplayMode.Flex : DisplayMode.None;
			SetTransportEnabled( problem is null && _preview.FrameCount > 1 );

			if ( problem is null && _sampledPosition != _preview.TimeNormalized )
			{
				Editor.Assets.PreviewClip.SamplePose( clip, _preview.TimeNormalized, _skeletonBones, _skeletonPose );
				_sampledPosition = _preview.TimeNormalized;
			}
		}

		UpdateTransport();
	}

	protected override Transform GetSkeletonBoneTransform( int index )
		=> _skeletonPose is not null && ReferenceEquals( _skeletonBones, PreviewSkeleton.Bones )
			? _skeletonPose[index] : base.GetSkeletonBoneTransform( index );

	private void SetTransportEnabled( bool enabled )
	{
		_transport.Style.Opacity = enabled ? 1 : 0.5f;
		_transport.Style.PointerEvents = enabled ? PointerEvents.All : PointerEvents.None;
		_scrubber.TickStep = _preview.FrameCount > 1 ? 1f / _preview.FrameCount : 0f;

		if ( enabled )
			return;

		_scrubber.Value = 0f;
		_timeLabel.Text = FormatTime( 0f );
		_durationLabel.Text = FormatTime( 0f );
	}

	private void UpdatePlaybackSettings()
	{
		if ( _previewLoop != _loop )
		{
			_previewLoop = _loop;
			_preview.Looping = _previewLoop;
		}

		if ( _previewSpeed != _speed )
		{
			_previewSpeed = _speed;
			_preview.PlaybackRate = _previewSpeed;
		}
	}

	private void SetPlaying( bool playing )
	{
		_playButton.Active = playing;
		_playButton.Icon = playing ? "pause" : "play_arrow";
		Scene.TimeScale = playing ? 1f : 0f;
	}

	private void OnPlayToggled( bool playing )
	{
		if ( playing && _preview.IsFinished )
			_preview.TimeNormalized = 0f;

		SetPlaying( playing );
	}

	private void Restart()
	{
		_preview.TimeNormalized = 0f;
	}

	private void GoToEnd()
	{
		SetPlaying( false );

		var duration = _preview.Duration;
		if ( duration <= 0f )
			return;

		_preview.Time = MathF.Max( duration - 1f / _preview.FrameRate, 0f );
	}

	private void StepFrame( int direction )
	{
		SetPlaying( false );

		var duration = _preview.Duration;
		if ( duration <= 0f )
			return;

		var frameRate = _preview.FrameRate;
		var end = MathF.Max( duration - 1f / frameRate, 0f );
		_preview.Time = (_preview.Time + direction / frameRate).Clamp( 0f, end );
	}

	private void BeginScrub()
	{
		_scrubbing = true;
		_resumeAfterScrub = _playButton.Active;
		SetPlaying( false );
	}

	private void EndScrub()
	{
		_scrubbing = false;
		SetPlaying( _resumeAfterScrub );
	}

	private void UpdateTransport()
	{
		if ( !_preview.HasClip )
			return;

		var duration = _preview.Duration;
		var time = _preview.Time.Clamp( 0f, duration );

		if ( !_scrubbing )
			_scrubber.Value = duration > 0f ? time / duration : 0f;

		PlayheadMoved?.Invoke( duration > 0f ? time / duration : 0f );

		_timeLabel.Text = FormatTime( time );
		_durationLabel.Text = FormatTime( duration );

		if ( _preview.IsFinished && _playButton.Active )
			SetPlaying( false );
	}

	private static string FormatTime( float seconds )
	{
		seconds = MathF.Max( seconds, 0f );
		var minutes = (int)(seconds / 60f);
		var remaining = seconds - minutes * 60f;
		return $"{minutes}:{remaining:00.000}";
	}

	/// <summary>
	/// The clip's own root motion says exactly where the model has travelled to at any point in
	/// time, so the ground is placed from that rather than integrated. Scrubbing jumps around,
	/// including backwards, which per-frame deltas can't describe.
	/// </summary>
	protected override void UpdateTreadmill()
	{
		if ( _preview.Clip is not { IsBound: true } clip )
		{
			Ground.Reset();
			return;
		}

		Ground.SetFromRootMotion( clip.GetRootMotion( _preview.TimeNormalized ) );
	}

	public override void OnDeleted()
	{
		_preview.Dispose();
		base.OnDeleted();
	}
}
