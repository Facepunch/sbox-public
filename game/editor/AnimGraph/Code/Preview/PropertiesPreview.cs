namespace Editor.AnimGraph;

/// <summary>
/// Independent clip or fixed-pose playback in the properties dock, using the same viewport
/// and display controls as the full-page previews.
/// </summary>
internal sealed class PropertiesPreview : ModelViewport
{
	private readonly ClipPreview _clip = new();
	private string _animation;
	private Vector2 _lastSize;

	public Nodes.AnimationPoseNode Pose { get; set; }
	public Data Graph { get; set; }
	public float PlaybackRate
	{
		get => _clip.PlaybackRate;
		set => _clip.PlaybackRate = value;
	}

	public PropertiesPreview( Data graph ) : base( "Properties Preview" )
	{
		Graph = graph;
		new PreviewOptions( this, "properties", PreviewOption.All & ~PreviewOption.RootMotion ).Build();
	}

	public void SetAnimation( string animation )
	{
		_animation = animation;
		Pose = null;
	}

	protected override void OnScenePreFrame()
	{
		SetModel( Graph?.TargetModel );

		if ( _lastSize != Box.Rect.Size )
		{
			_lastSize = Box.Rect.Size;
			FrameCamera();
		}

		_clip.Looping = Pose is null;
		_clip.Play( Renderer, _animation );

		if ( Pose is { } pose )
		{
			var time = pose.SelectedData.ResolveFixedTime( pose.FixedTime );
			if ( pose.UseFramesAsInput )
				_clip.Time = time / _clip.FrameRate;
			else
				_clip.TimeNormalized = time.Clamp( 0f, 1f );
		}
		else
		{
			_clip.Advance( RealTime.Delta );
		}
	}

	public override void OnDeleted()
	{
		_clip.Dispose();
		base.OnDeleted();
	}
}
