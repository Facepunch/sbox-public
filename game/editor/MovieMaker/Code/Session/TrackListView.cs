using Sandbox.MovieMaker;
using System.Linq;

namespace Editor.MovieMaker;

#nullable enable

/// <summary>
/// Describes which tracks should be shown in the track list / dope sheet.
/// </summary>
public sealed class TrackListView
{
	public Session Session { get; }
	public int StateHash { get; private set; }
	public TrackView? LastSelected { get; set; }

	public float Height { get; private set; }

	public MovieTime Duration => RootTracks
		.Select( x => x.Duration )
		.DefaultIfEmpty( MovieTime.Zero )
		.Max();

	private readonly SynchronizedSet<IProjectTrack, TrackView> _rootTracks;
	private readonly Dictionary<IProjectTrack, TrackView> _trackDict = new();
	private readonly Dictionary<Guid, TrackView> _tracksByGuid = new();

	public IReadOnlyList<TrackView> RootTracks => _rootTracks;

	public event Action<TrackListView>? Changed;

	public IEnumerable<TrackView> AllTracks => RootTracks.SelectMany( EnumerateDescendants );
	public IEnumerable<TrackView> VisibleTracks => RootTracks.SelectMany( EnumerateVisibleDescendants );
	public IEnumerable<TrackView> SelectedTracks => AllTracks.Where( x => x.IsSelected );

	public IEnumerable<TrackView> UnlockedTracks =>
		AllTracks.Where( x => x is { IsLocked: false } );
	public IEnumerable<TrackView> EditablePropertyTracks =>
		AllTracks.Where( x => x is { IsLocked: false, Target: ITrackProperty { CanWrite: true } } );

	public TrackView? Find( IProjectTrack track ) => _trackDict.GetValueOrDefault( track );

	public TrackView? Find( ITrack track )
	{
		return track switch
		{
			IProjectTrack projectTrack => Find( projectTrack ),
			IReferenceTrack refTrack => _tracksByGuid.GetValueOrDefault( refTrack.Id ),
			_ => track.Parent is { } parent ? Find( parent )?.Find( track.Name ) : null
		};
	}

	public TrackView? Find( GameObject go ) => AllTracks.FirstOrDefault( x =>
		x.Target is ITrackReference<GameObject> { IsBound: true } target && target.Value == go );
	public TrackView? Find( Component cmp ) => AllTracks.FirstOrDefault( x =>
		x.Target is ITrackReference { IsBound: true } target && target.Value == cmp );
	public TrackView? Find( MovieResource resource ) => AllTracks.FirstOrDefault( x =>
		x.Track is ProjectSequenceTrack );

	private static IEnumerable<TrackView> EnumerateDescendants( TrackView track ) =>
		[track, .. track.Children.SelectMany( EnumerateDescendants )];

	private static IEnumerable<TrackView> EnumerateVisibleDescendants( TrackView track ) =>
		track.IsExpanded
			? [track, .. track.Children.SelectMany( EnumerateVisibleDescendants )]
			: [track];

	public TrackListView( Session session )
	{
		Session = session;

		_rootTracks = new SynchronizedSet<IProjectTrack, TrackView>(
			AddRootTrack, RemoveRootTrack, UpdateRootTrack );

		Update();
	}

	private TrackView AddRootTrack( IProjectTrack source ) =>
		new( this, null, source, Session.Binder.Get( source ) );

	private void RemoveRootTrack( TrackView item ) => item.OnRemoved();
	private bool UpdateRootTrack( IProjectTrack source, TrackView item ) => item.Update();

	private readonly HashSet<MovieResource> _oldReferences = new();
	private readonly HashSet<MovieResource> _newReferences = new();

	/// <summary>
	/// Reference tracks in the project, so we know when the player needs to create or destroy targets for them.
	/// </summary>
	private readonly HashSet<Guid> _oldReferenceTracks = new();
	private readonly HashSet<Guid> _newReferenceTracks = new();

	public void Update()
	{
		if ( !_rootTracks.Update( Session.Project.RootTracks.Order() ) ) return;

		_trackDict.Clear();
		_tracksByGuid.Clear();

		_newReferences.Clear();
		_newReferenceTracks.Clear();

		foreach ( var trackView in AllTracks )
		{
			_trackDict[trackView.Track] = trackView;
			_tracksByGuid[trackView.Track.Id] = trackView;

			if ( trackView.Track is IProjectReferenceTrack )
			{
				_newReferenceTracks.Add( trackView.Track.Id );
			}

			foreach ( var reference in trackView.Track.References )
			{
				_newReferences.Add( reference );
			}
		}

		// Movies or reference tracks added / removed: create any missing targets, and destroy
		// auto-created targets that nothing references any more

		if ( !_oldReferences.SetEquals( _newReferences ) || !_oldReferenceTracks.SetEquals( _newReferenceTracks ) )
		{
			_oldReferences.Clear();
			_oldReferences.UnionWith( _newReferences );

			_oldReferenceTracks.Clear();
			_oldReferenceTracks.UnionWith( _newReferenceTracks );

			if ( !Session.IsRecording )
			{
				Session.Player.UpdateTargets();
			}
		}

		var position = 0f;
		var hashCode = new HashCode();

		foreach ( var track in _rootTracks )
		{
			track.UpdatePosition( ref position );
			hashCode.Add( track.StateHash );

			position += 8f;
		}

		StateHash = hashCode.ToHashCode();

		Height = position - 8f;

		Changed?.Invoke( this );
	}

	public void Frame()
	{
		foreach ( var track in _rootTracks )
		{
			track.Frame();
		}
	}

	public void DeselectAll()
	{
		LastSelected = null;

		foreach ( var view in SelectedTracks.ToArray() )
		{
			view.IsSelected = false;
		}
	}

	/// <summary>
	/// Makes sure all ancestors of the given tracks are expanded.
	/// </summary>
	public void ExpandAncestors( IEnumerable<IProjectTrack> tracks ) =>
		ExpandAncestors( tracks.Select( Find ).OfType<TrackView>() );

	/// <summary>
	/// Makes sure all ancestors of the given tracks are expanded.
	/// </summary>
	public void ExpandAncestors( IEnumerable<TrackView> trackViews )
	{
		var changed = false;

		foreach ( var trackView in trackViews )
		{
			changed |= trackView.Parent?.ExpandCore() ?? false;
		}

		if ( changed )
		{
			Update();
		}
	}

	public void SelectAll( IEnumerable<IProjectTrack> tracks ) =>
		SelectAll( tracks.Select( Find ).OfType<TrackView>() );

	public void SelectAll( IEnumerable<TrackView> trackViews )
	{
		DeselectAll();

		foreach ( var trackView in trackViews )
		{
			trackView.IsSelected = true;
		}
	}
}
