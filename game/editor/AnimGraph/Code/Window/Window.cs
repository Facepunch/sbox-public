using Sandbox.Helpers;
using Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Editing state and graph canvas owned by a single document tab.</summary>
public partial class Window : Panel
{
	private readonly AnimGraphWindow _editor;
	private Session _session;
	private View _graphView;
	private Properties _properties;
	private ClipList _clipList;
	private ParameterList _parameterList;
	private VariationEditor _variationEditor;
	private Preview _preview;
	private CompileLog _compileLog;
	private AnimationClipInfo _clipInfo;
	internal bool Saving { get; set; }
	internal bool Dirty { get; private set; }
	internal string FilePath => _session.SourceFile;
	internal string GraphPath => _asset?.Path;
	internal string DocumentName => _asset?.Name ?? "Untitled";
	internal string Caption => Dirty ? "*" + DocumentName : DocumentName;
	internal Action TitleChanged { get; set; }

	private Data _graph => _session.Graph;
	private Asset _asset => _session.Asset;

	internal StateMachineNode SelectedStateMachine => _selectedStateMachine;
	internal StateMachineCanvas StateMachineCanvas => _pageCanvas as StateMachineCanvas;

	public Data Graph => _graph;
	public Scene PreviewScene => _preview?.PreviewScene;
	internal SceneModel PreviewModel => _preview?.ModelRenderer?.SceneModel;
	internal bool IsPreviewPaused => _preview?.IsPaused ?? false;

	internal UndoSystem UndoSystem => _undoSystem;

	/// <summary> Warnings from the most recent compile, shown in the Compile Log dock. </summary>
	internal IReadOnlyList<Compiler.Warning> CompileWarnings { get; private set; } = [];

	/// <summary> Duration of the most recent compile in milliseconds, or null if nothing compiled yet. </summary>
	internal double? CompileTime { get; private set; }

	internal Window( AnimGraphWindow editor, Session session )
	{
		_editor = editor;
		_session = session;
		_undoSystem = new UndoSystem();
		// Undo pushes the redo entry after the document has been restored.
		_undoSystem.OnUndo += _ => _editor.UpdateToolbar( this );
		AddClass( "graph-document" );
		AcceptsFocus = true;
		BuildUI();
		OpenSession( session );
		EditorEvent.Register( this );
	}

	private void OpenSession( Session session )
	{
		_session = session;
		if ( _asset != null ) AddRecentFile( _asset.Path );
		_undoSystem.Initialize();
		SetGraph( _session.Graph );
		_savedState = _committedState;
		Dirty = _session.HasRepairs;
		_previewCompileStale = _session.HasRepairs;
		UpdateTitle();
	}

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		InvalidatePreviewCompile();
		_preview?.ClearRecording();
		SetPreviewGraph( null );
		foreach ( var panel in _auxiliaryPanels )
			if ( panel.IsValid && !panel.IsDeleting ) panel.Delete( true );
		base.OnDeleted();
	}

	internal void SetRecordingReviewMode( bool reviewing, bool paused ) => _preview?.SetRecordingReviewMode( reviewing, paused );
	internal bool ApplyRecordedUpdate( int updateIndex ) => _preview?.ApplyRecordedUpdate( updateIndex ) ?? false;

	private void SetGraph( Data graph )
	{
		ClearNotice();
		_session.ReplaceGraph( graph );
		_parameterReferences = null;
		_committedState = graph.Serialize( indented: false );
		_properties.Target = graph;
		_clipInfo = null;
		_clipList?.SetGraph( graph );
		_parameterList?.Rebuild();
		_variationEditor?.Rebuild();
		_preview?.ClearRecording();
		_preview?.RebuildModel();

		CompileWarnings = [];
		CompileTime = null;
		_compileLog?.Refresh();

		NavigateToRoot();
		_previewCompileStale = false;
		InvalidatePreviewCompile();
		UpdateSavedPreviewGraph();

		if ( _autoCompilePreviewEnabled )
			CompilePreview();
	}

	internal void ReflectChildParametersToParent( InternalReferencedGraphNode node )
	{
		if ( string.IsNullOrWhiteSpace( node.GraphPath ) )
		{
			Log.Warning( "AnimGraph: Cannot reflect parameters from an internal graph with no graph set" );
			return;
		}

		var asset = AssetSystem.FindByPath( node.GraphPath );
		if ( asset is null )
		{
			Log.Warning( $"AnimGraph: Cannot find internal graph '{node.GraphPath}'" );
			return;
		}

		try
		{
			if ( !Session.TryLoad( asset, out var childSession ) )
			{
				Log.Warning( $"AnimGraph: '{asset.Path}' has no editor document" );
				return;
			}

			var childGraph = childSession.Graph;
			var outputLog = new List<string>();
			PushGraphUndo( "Reflect Child Parameters" );
			var changed = _graph.ReflectParameters( childGraph, false, outputLog );
			PushGraphRedo();

			if ( changed )
				_parameterList.Rebuild();

			foreach ( var message in outputLog )
			{
				if ( message.Contains( "Incorrect", StringComparison.Ordinal ) )
					Log.Warning( $"AnimGraph: {message}" );
				else
					Log.Info( $"AnimGraph: {message}" );
			}
		}
		catch ( Exception exception )
		{
			Log.Warning( $"AnimGraph: Could not read parameters from '{asset.Path}': {exception.Message}" );
		}
	}

	internal const string RecentFilesCookie = "animgraph.recentfiles";
	private const int MaxRecentFiles = 10;

	private static void AddRecentFile( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) )
			return;

		var recent = EditorCookie.Get<List<string>>( RecentFilesCookie, [] );
		recent.RemoveAll( p => string.Equals( p, path, StringComparison.OrdinalIgnoreCase ) );
		recent.Insert( 0, path );

		if ( recent.Count > MaxRecentFiles )
			recent.RemoveRange( MaxRecentFiles, recent.Count - MaxRecentFiles );

		EditorCookie.Set( RecentFilesCookie, recent );
	}

	internal bool IsOpenGraph( string path ) => _editor.IsOpenGraph( path );

	internal void ShowInExplorer()
	{
		if ( FilePath is { Length: > 0 } path ) EditorUtility.OpenFolder( path );
	}

	internal bool Save( string path, bool overwriteChanges = false )
	{
		var sameFile = string.Equals( FilePath, path, StringComparison.OrdinalIgnoreCase );
		if ( sameFile && !overwriteChanges && CheckExternalChanges() ) return false;

		var showPreviewCompile = _previewCompileStale;
		InvalidatePreviewCompile();
		if ( showPreviewCompile ) SetPreviewCompiling( true );

		Compiler.Result result = null;

		try
		{
			result = _session.Save( path, sameFile && !overwriteChanges ? _session.Revision : null );
		}
		finally
		{
			if ( showPreviewCompile )
				SetPreviewCompiling( false );

			if ( result is null && _previewCompileStale && _autoCompilePreviewEnabled )
				CompilePreview();
		}

		foreach ( var warning in result.Warnings )
		{
			if ( warning.IsError )
				Log.Error( $"AnimGraph: {warning}" );
			else
				Log.Warning( $"AnimGraph: {warning}" );
		}

		AddRecentFile( _asset.Path );

		_savedState = _committedState;
		Dirty = false;
		ClearNotice();
		UpdateTitle();

		if ( !_preview.IsValid() )
			return true;

		try
		{
			ApplyPreviewCompile( _session.LastCompile );
		}
		catch ( Exception e )
		{
			ApplyPreviewFailure( e, "AnimGraph: saved successfully but failed to update preview" );
		}

		return true;
	}

}
