using Sandbox.Helpers;
using Sandbox.MovieMaker;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using static Editor.MovieMaker.Session;

namespace Editor.MovieMaker;

#nullable enable

public partial class MovieEditor : Widget, IHotloadManaged, IUndoSystemProvider
{
	public const string HelpUrl = "https://sbox.game/dev/doc/systems/movie-maker/";

	private static readonly ConditionalWeakTable<MovieEditor, object?> _editors = new();

	public static IEnumerable<Session> ActiveSessions => _editors
		.Select( x => x.Key )
		.Where( x => x.IsValid() )
		.Where( x => x.Session is not null )
		.Select( x => x.Session! );

	// We want sessions to survive entering play mode etc., so identify by MoviePlayer component ID
	// and which resource they're editing. A null resource means embedded.

	public readonly record struct SessionKey( Guid PlayerId, string? ResourcePath );

	private readonly Dictionary<SessionKey, Session> _sessions;

	public Session? Session { get; private set; }

	public ListPanel? ListPanel { get; private set; }
	public TimelinePanel? TimelinePanel { get; private set; }
	public HistoryPanel? HistoryPanel { get; private set; }

	private Button? _createPlayerButton;

	public bool ShowHistory
	{
		get => HistoryPanel is { Visible: true };
		set
		{
			if ( HistoryPanel is not { } history ) return;

			EditorCookie.Set( "moviemaker.showhistory", value );
			history.Visible = value;
		}
	}

	public MovieEditor( Widget parent, IReadOnlyDictionary<SessionKey, Session>? sessions = null ) : base( parent )
	{
		_editors.Add( this, null );
		_sessions = sessions?.ToDictionary() ?? new Dictionary<SessionKey, Session>();

		Layout = Layout.Column();
		FocusMode = FocusMode.TabOrClickOrWheel;

		MinimumSize = new Vector2( 800, 300 );

		UpdateEditorContext();

		if ( Session is null )
		{
			CreateStartupHelper();
		}

		EditorUtility.OnInspect += EditorUtility_OnInspect;
	}

	internal IReadOnlyDictionary<SessionKey, Session> Sessions => _sessions.ToImmutableDictionary();

	public override void OnDestroyed()
	{
		Session?.Deactivate();
		Session = null;

		_editors.Remove( this );

		EditorUtility.OnInspect -= EditorUtility_OnInspect;

		base.OnDestroyed();
	}

	[EditorEvent.Hotload]
	private void OnHotload()
	{
		Session?.TrackList.Update();
	}

	private void EditorUtility_OnInspect( EditorUtility.OnInspectArgs ev )
	{
		if ( GetMoviePlayer( ev.Object ) is { } player && Session?.Player != player )
		{
			Switch( player );
		}
	}

	private MoviePlayer? GetMoviePlayer( object? obj )
	{
		if ( obj is Array { Length: > 0 } array )
		{
			obj = array.GetValue( 0 );
		}

		return (obj as GameObject)?.GetComponent<MoviePlayer>();
	}

	private void Initialize( MoviePlayer player, IMovieResource? resource, SessionContext? context )
	{
		Session?.Deactivate();

		var key = new SessionKey( player.Id, (resource as MovieResource)?.ResourcePath );

		if ( _sessions.TryGetValue( key, out var session ) )
		{
			Session = session;
		}
		else
		{
			Session = _sessions[key] = new Session( resource );
		}

		Session.Initialize( this, player, context );

		Layout.Clear( true );

		var splitter = new Splitter( this );

		Layout.Add( splitter );

		// Timeline first, other panels depend on it

		TimelinePanel = new TimelinePanel( this, Session );
		ListPanel = new ListPanel( this, Session );
		HistoryPanel = new HistoryPanel( this, Session );

		splitter.AddWidget( ListPanel );
		splitter.AddWidget( TimelinePanel );
		splitter.AddWidget( HistoryPanel );

		splitter.SetCollapsible( 0, false );
		splitter.SetStretch( 0, 1 );
		splitter.SetCollapsible( 1, false );
		splitter.SetStretch( 1, 3 );

		HistoryPanel.Visible = EditorCookie.Get( "moviemaker.showhistory", false );

		Session.Activate();
	}

	/// <summary>
	/// Cancel importing movies into any of this editor's sessions.
	/// </summary>
	internal void CancelAllImports()
	{
		foreach ( var session in _sessions.Values )
		{
			session.CancelAllImports();
		}
	}

	public void CloseSession()
	{
		Layout.Clear( true );

		Session?.Deactivate();
		Session = null;

		ListPanel = null;
		TimelinePanel = null;
		HistoryPanel = null;

		CreateStartupHelper();
	}

	private void CreateStartupHelper()
	{
		var row = Layout.AddRow();

		row.AddStretchCell();

		var col = row.AddColumn();
		col.AddStretchCell();

		col.Add( new Label( "Create a Movie Player component to get started.\nThe Movie Player is responsible for playing a movie clip in-game." ) { Alignment = TextFlag.Center } );
		col.AddSpacingCell( 32 );

		_createPlayerButton = col.Add( new Button.Primary( "Create Movie Player Component", "add_circle" ) );
		_createPlayerButton.Clicked = CreateNewPlayer;

		UpdateCreatePlayerButton();

		col.AddStretchCell();

		row.AddStretchCell();

		Update();
	}

	private void UpdateCreatePlayerButton()
	{
		if ( !_createPlayerButton.IsValid() ) return;

		_createPlayerButton.Enabled = SceneEditorSession.Active is { Scene.IsValid: true };
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		UpdateEditorContext();
		UpdateCreatePlayerButton();

		Session?.Frame();
	}

	[Shortcut( "timeline.playtoggle", "Space", ShortcutType.Window )]
	public void PlayToggle()
	{
		if ( Session is null )
			return;

		Session.IsPlaying = !Session.IsPlaying;
	}

	[Shortcut( "timeline.recordtoggle", "ALT+F8", ShortcutType.Window )]
	public void RecordToggle()
	{
		if ( Session is null )
			return;

		Session.IsRecording = !Session.IsRecording;
	}

	[Shortcut( "timeline.navtostart", "Home", ShortcutType.Window )]
	public void NavigateToStart()
	{
		if ( Session is null )
			return;

		Session.PlayheadTime = 0d;
		TimelinePanel?.Timeline.PanToPlayheadTime();
	}

	[Shortcut( "timeline.navtoend", "End", ShortcutType.Window )]
	public void NavigateToEnd()
	{
		if ( Session is null )
			return;

		Session.PlayheadTime = Session.Duration;
		TimelinePanel?.Timeline.PanToPlayheadTime();
	}

	[Shortcut( "editor.save", "CTRL+S" )]
	public void OnSave()
	{
		Session?.Save();
	}

	[Event( "scene.beforesave" )]
	private static void OnSceneBeforeSave( Scene scene )
	{
		// Save all active sessions involving the saved scene

		foreach ( var moviePlayer in scene.Components.GetAll<MoviePlayer>( FindMode.EverythingInDescendants ) )
		{
			if ( ActiveSessions.FirstOrDefault( x => x.Player == moviePlayer ) is not { } session ) continue;

			try
			{
				if ( session.Resource is MovieResource )
				{
					session.Save();
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( ex );
			}
		}
	}

	/// <summary>
	/// Look for any clips we can edit. If the clip we're editing has gone - stop editing it.
	/// </summary>
	void UpdateEditorContext()
	{
		var activeEditorSession = SceneEditorSession.Active;
		var activeScene = activeEditorSession?.Scene;

		if ( activeScene?.IsLoading is true )
		{
			// Don't try to create a session while the scene is loading
			activeScene = null;
		}

		// The current session exists
		if ( Session is { } session )
		{
			// Whatever we were editing doesn't exist anymore!
			if ( !session.Player.IsValid || session.Player.Scene != activeScene || session.Player.Resource != session.Root.Resource )
			{
				// Sessions are kept to come back to, unless the player's gone for good

				if ( !session.Player.IsValid )
				{
					session.CancelAllImports();
				}

				CloseSession();
			}
		}

		// No active scene, can't open a player
		if ( activeScene is null ) return;

		// session is null, lets load the first player
		if ( Session is null )
		{
			if ( activeScene.GetAllComponents<MoviePlayer>().FirstOrDefault() is { } player )
			{
				Switch( player );
			}
		}
	}

	public void Switch( MoviePlayer player )
	{
		Initialize( player, player.Resource, null );
	}

	/// <summary>
	/// Switch <paramref name="player"/> to play <paramref name="resource"/>, and start editing it. The session
	/// assigns the resource to the player, so it can tell the scene has changed.
	/// </summary>
	private void Switch( MoviePlayer player, IMovieResource resource )
	{
		Initialize( player, resource, null );
	}

	public void EnterSequence( MovieResource resource, MovieTransform transform, MovieTimeRange timeRange )
	{
		var oldTimeline = TimelinePanel!.Timeline;

		var timeOffset = transform.Inverse * oldTimeline.TimeOffset;
		var pixelsPerSecond = (float)(transform.Inverse.Scale.FrequencyScale * oldTimeline.PixelsPerSecond);

		Initialize( Session!.Player, resource, new SessionContext( Session, transform, timeRange ) );

		TimelinePanel!.Timeline.SetView( timeOffset, pixelsPerSecond );
	}

	public void ExitSequence()
	{
		if ( Session?.Context is not { } context ) return;

		var oldTimeline = TimelinePanel!.Timeline;
		var timeOffset = Session.SequenceTransform * oldTimeline.TimeOffset;
		var pixelsPerSecond = (float)(Session.SequenceTransform.Scale.FrequencyScale * oldTimeline.PixelsPerSecond);

		var resource = Session.Resource;

		Session.Save();
		Initialize( Session.Player, context.Parent.Resource, context.Parent.Context );

		TimelinePanel!.Timeline.SetView( timeOffset, pixelsPerSecond );

		if ( resource is MovieResource movieResource )
		{
			Session.Project.RefreshSequenceTracks( movieResource );
		}
	}

	public void CreateNewPlayer()
	{
		using ( SceneEditorSession.Scope() )
		{
			var go = new GameObject( true, "New Movie Player" );
			go.Components.Create<MoviePlayer>();

			SceneEditorSession.Active.Selection.Set( go );
		}
	}

	public void SwitchToEmbedded()
	{
		if ( Session!.Resource is EmbeddedMovieResource ) return;

		// Replacing any embedded movie this player had before, so don't switch back to its session

		RemoveSession( new SessionKey( Session.Player.Id, null ) );

		Switch( Session.Player, new EmbeddedMovieResource
		{
			Compiled = Session.Resource.Compiled,
			EditorData = Session.Project.Serialize()
		} );
	}

	public void SwitchToNewEmbedded()
	{
		if ( Session is not { } session ) return;

		if ( session is { Resource: EmbeddedMovieResource, Project.IsEmpty: false } )
		{
			Dialog.AskConfirm( ConfirmSwitchToNewEmbedded, question: "The current embedded clip will be lost. Are you sure?" );
			return;
		}

		if ( session is { Resource: MovieResource resource, HasUnsavedChanges: true } )
		{
			Dialog.AskConfirm( () =>
			{
				session.Save();
				ConfirmSwitchToNewEmbedded();
			}, ConfirmSwitchToNewEmbedded, question: $"Save unsaved changes to {resource.ResourceName}.movie?", okay: "Save", cancel: "Don't Save" );
			return;
		}

		ConfirmSwitchToNewEmbedded();
	}

	private void ConfirmSwitchToNewEmbedded()
	{
		if ( Session is not { } session ) return;

		// We're deleting the old embedded session, so remove it from the active session list
		RemoveSession( new SessionKey( session.Player.Id, null ) );

		Switch( session.Player, new EmbeddedMovieResource() );
	}

	/// <summary>
	/// Forget a session we won't come back to, cancelling anything it's still importing.
	/// </summary>
	private void RemoveSession( SessionKey key )
	{
		if ( _sessions.Remove( key, out var removed ) )
		{
			removed.CancelAllImports();
		}
	}

	public void SwitchResource( MovieResource resource )
	{
		if ( Session is not { } session ) return;
		if ( session.Root.Resource == resource ) return;

		if ( session is { Resource: EmbeddedMovieResource, Project.IsEmpty: false } )
		{
			Dialog.AskConfirm( () =>
			{
				ConfirmedSwitchResource( resource );
			}, question: "Switching to a clip resource will cause your embedded clip to be lost. Are you sure?" );
			return;
		}

		if ( session is { Resource: MovieResource unsaved, HasUnsavedChanges: true } )
		{
			Dialog.AskConfirm( () =>
				{
					session.Save();
					ConfirmedSwitchResource( resource );
				}, () => ConfirmedSwitchResource( resource ), question: $"Save unsaved changes to {unsaved.ResourceName}.movie?",
				okay: "Save", cancel: "Don't Save" );
			return;
		}

		ConfirmedSwitchResource( resource );
	}

	private void ConfirmedSwitchResource( MovieResource resource )
	{
		Switch( Session!.Player, resource );
	}

	public void SaveFileAs() => SaveAsDialog( "Save Movie As..",
		() => new CreateSequenceResult( new MovieResource { Compiled = Session!.Project.Compile(), EditorData = Session.Project.Serialize() } ),
		result => ConfirmedSwitchResource( result.Resource ) );

	public void SaveAsDialog( string title, Func<CreateSequenceResult> createResource, Action<CreateSequenceResult>? afterSave = null )
	{
		var fd = new FileDialog( null );
		fd.Title = title;
		fd.Directory = Project.Current.GetAssetsPath();
		fd.DefaultSuffix = $".movie";
		fd.SetFindFile();
		fd.SetModeSave();
		fd.SetNameFilter( $"Movie Clip File (*.movie)" );

		if ( !fd.Execute() )
			return;

		var sceneAsset = AssetSystem.CreateResource( "movie", fd.SelectedFile );
		var result = createResource();

		sceneAsset.SaveToDisk( result.Resource );

		afterSave?.Invoke( result );
	}

	/// <summary>
	/// Returns true if the given movie <paramref name="resource"/> has an open session.
	/// This includes parent sessions of the current session, for nested movies.
	/// </summary>
	public bool IsMovieOpen( IMovieResource resource ) => FindSession( resource ) is not null;

	/// <summary>
	/// Returns an open movie session for the given <paramref name="resource"/>, or
	/// null if it isn't currently being edited. This includes parent sessions for nested movies.
	/// </summary>
	public Session? FindSession( IMovieResource resource )
	{
		var session = Session;

		while ( session is not null )
		{
			if ( session.Resource == resource ) return session;

			session = session.Parent;
		}

		return null;
	}

	IUndoSystem? IUndoSystemProvider.UndoSystem => Session?.History;
}
