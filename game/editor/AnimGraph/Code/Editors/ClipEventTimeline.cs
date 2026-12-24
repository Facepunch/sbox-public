using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.AnimGraph;

internal sealed class ClipEventTimeline : Panel
{
	public Action<string> Edited { get; set; }
	public Action<float> Scrubbed { get; set; }
	public Action<ClipDocument.Track, ClipDocument.Event> Selected { get; set; }
	public Action EditRequested { get; set; }
	public Action FinishEdit { get; set; }

	private readonly ClipEventLanes _lanes;
	private readonly Panel _transportGroup;
	private readonly ClipEventRuler _ruler;
	private readonly ClipEventRuler _frameRuler;
	private readonly UI.Label _status;
	private readonly UI.Label _frameRate;
	private readonly UI.Button _addTrack;
	private readonly UI.Button _addEvent;
	public float Duration { get; private set; }
	private ClipDocument _document;
	private ClipDocument.Track _track;
	private ClipDocument.Event _event;
	private int _frameCount;
	private string _emptyHint;
	private float LastFrame => MathF.Max( _frameCount - 1, 1 );
	private int _trackIndex = -1;
	private int _eventIndex = -1;

	public bool ReadOnly { get; init; }

	public ClipEventTimeline()
	{
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexGrow = 1;
		Style.MinHeight = 0;
		var header = AddChild<UI.Toolbar>();
		_addTrack = header.AddButton( "", "playlist_add", OpenAddTrackMenu );
		_addTrack.Tooltip = "Add a track";
		_addEvent = header.AddButton( "Add Event", "add", AddEventAtPlayhead );
		_addEvent.Tooltip = "Add an event at the playhead";
		_transportGroup = header.Add.Panel();
		_transportGroup.Style.FlexGrow = 1;
		_lanes = new ClipEventLanes( this )
		{
			Selected = Select,
			AddEvent = ( track, frame ) => AddEvent( track, frame ),
			EditEvent = () => EditRequested?.Invoke(),
			DeleteEvent = DeleteEvent,
			ContextMenu = OpenContextMenu,
			MoveTrack = MoveTrack,
			Scrubbed = Seek,
			Edited = () => Commit( "Move Event" )
		};
		header.AddToggle( "", "straighten", true, value => _lanes.SnapToFrames = value ).Tooltip = "Snap to frames. Hold Ctrl to bypass.";
		_frameRate = header.Add.Label( "" );
		header.AddButton( "", "fit_screen", _lanes.Fit ).Tooltip = "Fit timeline (F)";
		_ruler = AddChild( new ClipEventRuler( _lanes, true ) );
		var scroll = Add.Panel();
		scroll.Style.FlexGrow = 1;
		scroll.Style.MinHeight = 0;
		scroll.Style.FlexDirection = FlexDirection.Column;
		scroll.Style.Overflow = OverflowMode.Scroll;
		scroll.AddChild( _lanes );
		_lanes.Scrolled = delta => scroll.ScrollOffset += new Vector2( 0, delta );
		_frameRuler = AddChild( new ClipEventRuler( _lanes, false ) );
		_status = Add.Label( "" );
		GraphClipboard.Bind( this, Copy, Copy, () => PasteEvents( Playhead * LastFrame ) );

		void Copy() => CopyEvents( _track, _event );
	}

	public float Playhead
	{
		get => _lanes.Playhead;
		set
		{
			_lanes.Playhead = value.Clamp( 0, 1 );
		}
	}

	public void SetClip( ClipDocument document, int frameCount, float duration, string emptyHint )
	{
		FinishEditing();
		if ( _document != document )
			_trackIndex = _eventIndex = -1;
		_document = document;
		_frameCount = frameCount;
		_emptyHint = emptyHint;
		Duration = duration;
		_lanes.FrameRate = duration > 0 ? LastFrame / duration : 30;
		_frameRate.Text = $"{_lanes.FrameRate:0.##} fps";
		Refresh();
	}

	public void Refresh()
	{
		_lanes.SetClip( _document, _frameCount, _emptyHint );
		var track = _document?.Tracks.ElementAtOrDefault( _trackIndex );
		SetSelection( track, track?.Events.ElementAtOrDefault( _eventIndex ), false );
		UpdateView();
	}

	public void RefreshEvent() => UpdateView();

	public void SetTransport( Panel transport ) => transport.Parent = _transportGroup;

	public void FinishEditing()
	{
		FinishEdit?.Invoke();
		_lanes.FinishDrag();
	}

	private bool IsLive( ClipDocument.Track track ) => track is not null && _document?.Tracks.Contains( track ) == true;

	internal void Select( ClipDocument.Track track, ClipDocument.Event item ) => SetSelection( track, item, true );

	private void SetSelection( ClipDocument.Track track, ClipDocument.Event item, bool reveal )
	{
		FinishEdit?.Invoke();
		_track = track;
		_event = item;
		_lanes.SelectedTrack = track;
		_lanes.SelectedEvent = item;
		_trackIndex = _document?.Tracks.IndexOf( track ) ?? -1;
		_eventIndex = track?.Events.IndexOf( item ) ?? -1;
		Selected?.Invoke( track, item );
		_addEvent.Disabled = _document == null || ReadOnly;
		_lanes.UpdateTracks();
		if ( reveal && item is not null )
		{
			if ( item.DurationFrames <= 0 )
				Seek( item.StartFrame / LastFrame );
			EditRequested?.Invoke();
		}
	}

	private void Seek( float position )
	{
		Playhead = position;
		Scrubbed?.Invoke( Playhead );
	}

	private void UpdateView()
	{
		_addTrack.Disabled = _document == null || ReadOnly;
		_addEvent.Disabled = _document == null || ReadOnly;
		_ruler.Style.Display = _document == null ? DisplayMode.None : DisplayMode.Flex;
		_frameRuler.Style.Display = _document == null ? DisplayMode.None : DisplayMode.Flex;
		var problem = ClipEventTypes.Problem( _document, LastFrame );
		_status.Text = problem ?? string.Empty;
		_status.Style.FontColor = GraphColors.Yellow;
		_status.Style.Display = problem == null ? DisplayMode.None : DisplayMode.Flex;
		_lanes.UpdateTracks();
	}

	private void Commit( string name )
	{
		Edited?.Invoke( name );
		if ( IsValid )
			UpdateView();
	}

	private void OpenAddTrackMenu()
	{
		if ( _document is null || ReadOnly )
			return;
		var menu = new UI.Menu();
		menu.AddOption( "Animation Events", "bolt", () => AddTrack( ClipEventTypes.Generic ) );
		menu.AddOption( "ID Events", "label_important", () => AddTrack( ClipEventTypes.ID ) );
		menu.AddOption( "Foot Events", "directions_walk", () => AddTrack( ClipEventTypes.Foot ) );
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private void AddEventAtPlayhead()
	{
		if ( _document is null || ReadOnly )
			return;

		var track = IsLive( _track ) ? _track : _document.Tracks.FirstOrDefault( track => track.EventClass == ClipEventTypes.Generic );
		if ( track is null )
		{
			track = _document.AddTrack( ClipEventTypes.Generic );
			_lanes.SetClip( _document, _frameCount, _emptyHint );
		}
		AddEvent( track, Playhead * LastFrame );
	}

	private void AddTrack( string eventClass )
	{
		if ( _document is null || ReadOnly )
			return;
		var track = _document.AddTrack( eventClass );
		_lanes.SetClip( _document, _frameCount, _emptyHint );
		Select( track, null );
		Commit( "Add Track" );
	}

	private void MoveTrack( ClipDocument.Track track, int index )
	{
		if ( !IsLive( track ) || ReadOnly )
			return;

		FinishEditing();
		if ( !_document.MoveTrack( track, index ) )
			return;

		_lanes.SetClip( _document, _frameCount, _emptyHint );
		SetSelection( track, track == _track ? _event : null, false );
		Commit( "Move Track" );
	}

	private void RemoveTrack( ClipDocument.Track track )
	{
		if ( !IsLive( track ) || ReadOnly )
			return;
		FinishEditing();
		_document.RemoveTrack( track );
		Refresh();
		Commit( "Delete Track" );
	}

	private void DeleteTrack( ClipDocument.Track track )
	{
		if ( track.Events.Count == 0 )
		{
			RemoveTrack( track );
			return;
		}
		Prompt.Confirm( this, $"Delete this {ClipEventTypes.Title( track.EventClass )} track and its {track.Events.Count} events?", "Delete", () => RemoveTrack( track ) );
	}

	private void AddEvent( ClipDocument.Track track, float frame, string name = ClipEventTypes.ManagedName )
	{
		if ( !IsLive( track ) || ReadOnly )
			return;
		FinishEdit?.Invoke();
		var item = track.AddEvent( (_lanes.SnapToFrames ? MathF.Round( frame ) : frame).Clamp( 0, LastFrame ) );
		if ( track.EventClass == ClipEventTypes.Generic )
			item.Name = name;
		Select( track, item );
		Commit( "Add Event" );
	}

	private void DeleteEvent()
	{
		if ( !IsLive( _track ) || _event is null || ReadOnly )
			return;
		FinishEdit?.Invoke();
		_track.RemoveEvent( _event );
		Select( _track, null );
		Commit( "Delete Event" );
	}

	private void ToggleSyncTrack( ClipDocument.Track track )
	{
		if ( !IsLive( track ) || ReadOnly )
			return;
		_document.SetSyncTrack( track, !track.IsSyncTrack );
		Commit( "Set Sync Track" );
	}

	private void ToggleDisabled( ClipDocument.Track track )
	{
		if ( !IsLive( track ) || ReadOnly )
			return;
		track.IsDisabled = !track.IsDisabled;
		Commit( "Toggle Track" );
	}

	private void OpenContextMenu( ClipDocument.Track track, float frame )
	{
		if ( _document is null )
			return;
		var menu = new UI.Menu();
		if ( IsLive( track ) )
		{
			if ( _event is not null )
			{
				menu.AddOption( "Edit Event", "edit", () => EditRequested?.Invoke() );
				menu.AddOption( "Copy Event", "content_copy", () => CopyEvents( track, _event ) );
				menu.AddOption( "Delete Event", "delete", DeleteEvent ).Enabled = !ReadOnly;
				menu.AddSeparator();
			}
			menu.AddOption( "Add Event Here", "add", () => AddEvent( track, frame ) ).Enabled = !ReadOnly;
			if ( track.EventClass == ClipEventTypes.Generic )
				menu.AddOption( "Add Native Event Here", "settings", () => AddEvent( track, frame, "" ) ).Enabled = !ReadOnly;
			menu.AddOption( "Copy Track", "content_copy", () => CopyEvents( track ) );
		}
		menu.AddOption( "Copy All Tracks", "content_copy", () => CopyEvents() ).Enabled = _document.Tracks.Count > 0;
		menu.AddOption( "Paste", "content_paste", () => PasteEvents( frame ) ).Enabled = !ReadOnly
			&& (GraphClipboard.CanPaste( TracksClipboardIdent ) || GraphClipboard.CanPaste( EventClipboardIdent ));

		if ( IsLive( track ) )
		{
			menu.AddSeparator();
			var index = _document.Tracks.IndexOf( track );
			menu.AddOption( "Move Up", "arrow_upward", () => MoveTrack( track, index - 1 ) ).Enabled = !ReadOnly && index > 0;
			menu.AddOption( "Move Down", "arrow_downward", () => MoveTrack( track, index + 1 ) ).Enabled = !ReadOnly && index < _document.Tracks.Count - 1;
			menu.AddSeparator();
			var sync = menu.AddOption( "Sync Track", "sync", () => ToggleSyncTrack( track ) );
			sync.Checked = track.IsSyncTrack;
			sync.Enabled = !ReadOnly;
			sync.Tooltip = "Divide the clip into phases at this track's events";
			var disabled = menu.AddOption( "Disabled", "block", () => ToggleDisabled( track ) );
			disabled.Checked = track.IsDisabled;
			disabled.Enabled = !ReadOnly;
			menu.AddSeparator();
			menu.AddOption( "Delete Track", "delete_sweep", () => DeleteTrack( track ) ).Enabled = !ReadOnly;
		}
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private const string TracksClipboardIdent = "animgraph-clip-tracks";
	private const string EventClipboardIdent = "animgraph-clip-event";

	private void CopyEvents( ClipDocument.Track track = null, ClipDocument.Event item = null )
	{
		if ( _document is null || (track is not null && !IsLive( track )) || (item is not null && (track is null || !track.Events.Contains( item ))) )
			return;
		var copy = ClipDocument.Create();
		if ( item is not null )
			copy.AddTrack( track.EventClass ).AddEvent( item );
		else
			foreach ( var source in track is null ? _document.Tracks : [track] )
				copy.AddTrack( source );
		GraphClipboard.Copy( item is null ? TracksClipboardIdent : EventClipboardIdent, copy.SerializeEvents() );
	}

	private void PasteEvents( float frame )
	{
		if ( _document is null || ReadOnly )
			return;
		var singleEvent = GraphClipboard.CanPaste( EventClipboardIdent );
		if ( !GraphClipboard.TryPaste( singleEvent ? EventClipboardIdent : TracksClipboardIdent, out var json ) )
			return;
		try
		{
			if ( JsonNode.Parse( json ) is not JsonArray tracks )
				throw new JsonException( "Expected event tracks." );
			var copy = ClipDocument.Create();
			copy.Restore( json );
			if ( copy.Tracks.Count == 0 || copy.Tracks.Count != tracks.Count
				|| (singleEvent && (copy.Tracks.Count != 1 || copy.Tracks[0].Events.Count != 1)) )
				throw new JsonException( "Clipboard contains no valid events." );
			foreach ( var track in copy.Tracks )
				foreach ( var item in track.Events )
				{
					item.StartFrame = (singleEvent ? (_lanes.SnapToFrames ? MathF.Round( frame ) : frame) : item.StartFrame).Clamp( 0, LastFrame );
					item.DurationFrames = item.DurationFrames.Clamp( 0, LastFrame - item.StartFrame );
				}
			FinishEdit?.Invoke();
			ClipDocument.Track selectedTrack;
			ClipDocument.Event selectedEvent = null;
			if ( singleEvent )
			{
				var source = copy.Tracks[0];
				selectedTrack = IsLive( _track ) && _track.EventClass == source.EventClass ? _track
					: _document.Tracks.FirstOrDefault( track => track.EventClass == source.EventClass ) ?? _document.AddTrack( source.EventClass );
				selectedEvent = selectedTrack.AddEvent( source.Events[0] );
			}
			else
			{
				selectedTrack = null;
				foreach ( var source in copy.Tracks )
				{
					var added = _document.AddTrack( source );
					if ( added.IsSyncTrack )
						_document.SetSyncTrack( added, true );
					selectedTrack ??= added;
				}
			}
			_lanes.SetClip( _document, _frameCount, _emptyHint );
			Select( selectedTrack, selectedEvent );
			Commit( "Paste Events" );
		}
		catch ( JsonException exception )
		{
			Log.Warning( $"Couldn't paste animation events: {exception.Message}" );
			_status.Text = "Couldn't paste animation events: invalid clipboard data.";
			_status.Style.FontColor = GraphColors.Red;
			_status.Style.Display = DisplayMode.Flex;
		}
	}

	public override void OnDeleted()
	{
		FinishEditing();
		base.OnDeleted();
	}
}
