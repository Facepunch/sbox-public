using Sandbox.UI.Construct;
using Sandbox.UI;
namespace Editor.AnimGraph;

public sealed class ClipAssetEditor : AssetDocumentEditor
{
	private ClipAssetPreview _clipPreview;
	private Panel _clipSettings;
	private ClipEventTimeline _timeline;
	private ClipEventProperties _eventProperties;
	private ClipDocument Document => Session.Document as ClipDocument;

	private ClipAssetEditor() : base( "Clip", "movie" ) { }

	[EditorForAssetType( "anim" )]
	public static void OpenAsset( Asset asset ) => new ClipAssetEditor().AssetOpen( asset );

	private protected override IAnimationDocument LoadDocument( string path ) => ClipDocument.Load( path );

	protected override void CreateEditor( Panel center, Panel settings )
	{
		_clipPreview = center.AddChild( new ClipAssetPreview( Asset, OnPreviewModelChanged ) );
		_clipSettings = settings;
		_eventProperties = new ClipEventProperties { Edited = OnEventEdited, Scrubbed = _clipPreview.ScrubTo };
	}

	protected override void RegisterDocks()
	{
		base.RegisterDocks();
		_timeline = new ClipEventTimeline
		{
			ReadOnly = Session.ReadOnly,
			Edited = Commit,
			FinishEdit = _eventProperties.CommitEdit,
			Selected = OnEventSelected,
			EditRequested = ShowEventProperties,
			Scrubbed = _clipPreview.ScrubTo
		};
		_clipPreview.PlayheadMoved = OnPreviewPlayheadMoved;
		_timeline.SetTransport( _clipPreview.MoveTransportTo( _timeline ) );
		Register( "Timeline", "view_timeline" ).AddChild( _timeline );
		Register( "Event Properties", "bolt" ).AddChild( _eventProperties );
	}

	protected override void ArrangeDocks()
	{
		base.ArrangeDocks();
		Docks.Dock( "Timeline", "Preview", DockPosition.Bottom, 0.32f );
		Docks.Dock( "Event Properties", "Settings" );
		Docks.Activate( "Settings" );
	}

	private void ShowEventProperties() => ShowDock( "Event Properties" );

	private void OnEventSelected( ClipDocument.Track track, ClipDocument.Event item )
		=> _eventProperties.SetEvent( item, track?.EventClass, Session.ReadOnly );

	private void OnEventEdited()
	{
		Commit( "Edit Event" );
		_timeline.RefreshEvent();
	}

	private void OnPreviewPlayheadMoved( float position ) => _timeline.Playhead = position;

	protected override void RefreshDocument()
	{
		_clipSettings.DeleteChildren( true );
		if ( Document != null ) _clipSettings.AddChild( new AnimationSettings( Document, Session.ReadOnly, Commit ) );
		else _clipSettings.Add.Label( "A readable source .anim document is required to edit clip settings." );
		BindTimeline();
	}

	private void BindTimeline()
	{
		var clip = Clip.Load( Asset.Path );
		var frames = clip?.FrameCount ?? 0;
		_eventProperties.FrameCount = frames;
		_timeline.SetClip( frames > 1 ? Document : null, frames, clip?.Duration ?? 0, "Compile this clip with at least two frames to edit events." );
	}

	protected override void UpdatePreview() => _clipPreview.SetDocument( Document, Session.ReadOnly );

	protected override void RefreshCompiledAsset()
	{
		var clip = Clip.Load( Asset.Path );
		if ( (clip?.FrameCount ?? 0) == _eventProperties.FrameCount && (clip?.Duration ?? 0) == _timeline.Duration )
			return;

		var position = _clipPreview.PlaybackPosition;
		var playing = _clipPreview.IsPlaying;
		BindTimeline();
		_clipPreview.ScrubTo( position );
		_clipPreview.IsPlaying = playing;
	}

	protected override void FinishEditing()
	{
		base.FinishEditing();
		_timeline?.FinishEditing();
	}
}
