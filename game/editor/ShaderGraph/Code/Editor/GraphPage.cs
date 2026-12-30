using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>A document session shared by the panel workspace, preview and MCP.</summary>
internal sealed partial class GraphPage : IDisposable, IHotloadManaged
{
	private readonly SurfacePreview preview;
	private string level;
	private GraphDocument document;
	private GraphAssets.FileRevision savedFiles;
	private GraphSnapshot compilerSnapshot;
	private long snapshotNodeRevision;
	private GraphAssets.SavedOutput savedOutput;
	private long savedShaderVersion;
	private long saveRequest;
	private long preparingVersion;
	private Task<string> preparingSave;
	private Task<string> publishingSave;
	private bool Publishing => publishingSave is { IsCompleted: false };
	private readonly Guid session = Guid.NewGuid();
	private string path;
	public bool IsFunction { get; }
	internal bool FunctionFileChanged { get; set; }
	internal string PublishedRevision => savedOutput?.Revision;
	private long notifiedShaderRevision, notifiedInterfaceRevision;
	private bool notifiedDirty;
	private bool ShaderChangePending => notifiedShaderRevision != document.History.ShaderRevision;
	private bool InterfaceChangePending => notifiedInterfaceRevision != document.InterfaceRevision;
	private List<FunctionValue> functionValues;
	public string FilePath => path;
	internal bool IsRecovered => GraphRecovery.IsCopy( path );
	internal string Title
	{
		get => field ??= IsRecovered ? GraphRecovery.Name( path ) + " (Recovered)" : Path.GetFileNameWithoutExtension( path );
		private set;
	}
	public bool Dirty => document.History.Dirty;
	public event Action Changed;

	internal GraphRecovery Recovery { get; private set; }

	// Node implementations and defaults can change when this assembly is replaced.
	// Rebuild each tab on its next active frame, after the node catalog has refreshed.
	private bool reloadNodes;

	void IHotloadManaged.Created( IReadOnlyDictionary<string, object> state )
	{
		compilerSnapshot = null;
		savedOutput = null;
		reloadNodes = true;
	}

	internal void Checkpoint()
	{
		if ( !Dirty || PendingEdit != null ) return;
		Recovery ??= new( GraphRecovery.Folder, path );
		Recovery.Capture( document );
	}

	public bool IsOpen { get; private set; } = true;
	internal SurfacePreview Preview => preview;
	internal GraphDiagnostic Diagnostic { get; private set; }
	internal string Message { get; private set; }
	internal string ModelError { get; private set; }
	internal event Action StatusChanged;

	/// <summary>Build the document, node models and detached inspector on the file worker.
	/// Only the editor thread attaches panels or creates the preview scene.</summary>
	internal static Task<GraphPage> LoadAsync( string path, SurfacePreview.Viewport viewport, bool preparePreview, bool prepareInspector )
	{
		// The project cookie store belongs to the editor thread. Only pass its immutable value to the worker.
		var cookie = ProjectCookie.GetString( ViewKey( path ) );
		return Task.Run( () => new GraphPage( path, GraphAssets.Load( path, resumeHistory: true ), viewport, preparePreview, prepareInspector, cookie ) );
	}

	private GraphPage( string path, GraphAssets.GraphFile file, SurfacePreview.Viewport viewport, bool preparePreview, bool prepareInspector, string cookie )
	{
		this.path = path;
		IsFunction = path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase );
		document = file.Document;
		savedFiles = GraphAssets.ReadRevisions( path, file.Revision );
		savedOutput = file.Output;
		savedShaderVersion = document.History.ShaderVersion;
		// The detached inspector reads only the two surface options. Prepare its controls
		// while the file worker resolves node definitions and external functions.
		var saved = SavedView.Read( cookie );
		Inspector = new( this );
		if ( prepareInspector && saved?.Group == null && document.HasSurfaceSettings )
			Parallel.Invoke( document.PrepareForEditor, Inspector.PrepareSurface );
		else
			document.PrepareForEditor();

		var snapshot = new GraphSnapshot( document );
		compilerSnapshot = snapshot;
		snapshotNodeRevision = document.NodeRevision;
		notifiedInterfaceRevision = document.InterfaceRevision;
		if ( IsFunction ) document.History.BeginFunctionFrame();

		preview = new SurfacePreview( viewport, document, path, snapshot, preparePreview, (message, diagnostic) =>
		{
			Message = string.IsNullOrWhiteSpace( message ) ? null : message;
			if ( diagnostic != null || string.IsNullOrEmpty( message ) ) Diagnostic = diagnostic;
			StatusChanged?.Invoke();
		}, error =>
		{
			ModelError = error;
			StatusChanged?.Invoke();
		} );
		preview.RefreshGraph();
		PrepareView( saved );
	}

	public void Dispose()
	{
		if ( !IsOpen ) return;
		IsOpen = false;
		CancelPendingSave();
		SaveView();
		view?.Delete();
		Inspector.Delete( true );
		preview.Dispose();
	}

	internal void UseModelAsset( string file ) => Run( () =>
	{
		var asset = AssetSystem.FindByPath( file ) ?? AssetSystem.FindByPath( file + "_c" );
		var model = asset?.RelativePath;
		if ( model?.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) == true ) model = model[..^2];
		if ( model == null || !model.EndsWith( ".vmdl", StringComparison.OrdinalIgnoreCase ) )
			throw new InvalidDataException( "Choose a .vmdl from the project or a mounted library." );
		SetPreviewModel( model );
	} );

	internal void SetPreviewModel( string model )
	{
		if ( !IsOpen || model == document.PreviewModel ) return;
		Edit( "Change Preview Model", () => document.PreviewModel = model, layoutOnly: true );
	}

	public void ImageChanged( string asset ) => preview.ImageChanged( asset );

	public void UpdateCallers()
	{
		if ( valueEditor != null && !EditingValue( valueEditor ) )
		{
			valueEditor = null;
			if ( document.History.EditingValue ) Commit();
		}
		if ( IsFunction && IsOpen )
		{
			// After an external edit, even undoing a layout change can switch callers
			// between the open draft and a different function on disk.
			bool sourceChanged = FunctionFileChanged && notifiedDirty != Dirty;
			notifiedDirty = Dirty;
			bool shader = sourceChanged || ShaderChangePending;
			bool ports = sourceChanged || InterfaceChangePending;
			if ( shader || ports )
			{
				notifiedShaderRevision = document.History.ShaderRevision;
				notifiedInterfaceRevision = document.InterfaceRevision;
				var values = sourceChanged ? null : ReadFunctionValues();
				ShaderGraphWindow.FunctionDraftChanged( path, ports, shader, values );
				document.History.BeginFunctionFrame();
			}
		}
	}

	// A null node addresses the named public argument across all calls.
	internal readonly record struct FunctionValue( string Node, string Port, SurfaceCompiler.PreviewValue Value );

	// Read the final value of each edited socket once per frame, even with several callers.
	// Undo can restore an invalid import. Validate the full batch before publishing any values.
	private List<FunctionValue> ReadFunctionValues()
	{
		if ( document.History.PreviewChanges is not { Count: > 0 } edits ) return null;
		functionValues ??= new();
		functionValues.Clear();
		Span<float> buffer = stackalloc float[4];
		try
		{
			foreach ( var (key, edit) in edits )
			{
				var node = key.Node;
				if ( edit.Option is {} option )
				{
					if ( option.Choice?.Preview == ChoicePreview.ImportOnly ) continue;
					var index = option.Choice?.PreviewIndex( node ) ?? option.Index;
					if ( index < 0 ) return null;
					functionValues.Add( new( node.Id, option.Name, new( [index] ) ) );
				}
				else if ( edit.Input is {} input )
				{
					if ( input.IsRequired && !node.HasOverride( input ) ) return null;
					var values = buffer[..input.Width];
					node.ReadValues( input, values );
					functionValues.Add( node.Kind == "SubgraphInput"
						? new( null, node.FunctionArgument().Name, new( values ) )
						: new( node.Id, input.Name, new( values ) ) );
				}
				else if ( node.Kind == "ColorRamp" )
				{
					functionValues.Add( new( node.Id, "Gradient", new( node.ReadRamp() ) ) );
				}
				else
				{
					var type = NodeCatalog.Find( node.Kind );
					if ( type.HasImage )
					{
						if ( node.TextureDefault is not {} color ) return null;
						functionValues.Add( new( node.Id, "Image", new( color ) ) );
					}
					else functionValues.Add( new( node.Id, null, new( node.Constant( type.ConstantWidth ) ) ) );
				}
			}
			return functionValues;
		}
		catch ( Exception e ) when ( GraphDocument.IsFunctionReadError( e ) ) { return null; }
	}

	internal void RefreshFunctionPaths()
	{
		if ( !document.HasFunctionCalls ) return;
		bool moved = false;
		foreach ( var node in document.NodeModels )
		{
			if ( node.Kind != "SubgraphNode" || !node.ResolveFunction() ) continue;
			document.NotifyShaderNodeChanged( node );
			moved = true;
		}
		if ( !moved ) return;

		if ( initialized ) SyncNodes( SelectedIds(), node => node.Kind == "SubgraphNode" );
		else ClearNodes();
		preview.RefreshGraph();
	}

	internal void RefreshFunction( string path, GraphDocument.Signature? signature, bool shader, List<FunctionValue> values )
	{
		if ( signature is {} value )
		{
			var change = document.RefreshSignature( path, value );
			if ( change != GraphDocument.SignatureChange.None ) RefreshCalls( path, change );
			if ( change is GraphDocument.SignatureChange.Ports or GraphDocument.SignatureChange.Widths ) values = null;
		}
		if ( shader )
		{
			document.InvalidateFunctionStages( path );
			preview.FunctionChanged( path, values );
			foreach ( var tile in visiblePreviews ) tile.FunctionChanged( path, values );
		}
	}

	internal void CancelPendingSave()
	{
		saveRequest++;
		preparingSave = null;
	}

	/// <summary>Returns the published revision, or null when closing the tab or a newer save supersedes this request.</summary>
	public Task<string> SaveAsync()
	{
		document.History.Commit();
		return SaveCurrentVersion();
	}

	// A recovered tab has no asset of its own yet. Keep its history and canvas when it gets one.
	internal async Task<bool> SaveAsAsync( string destination, GraphAssets.FileRevision expected )
	{
		Commit();
		var version = document.History.Version;
		var recovered = IsRecovered;
		var saved = await GraphAssets.SaveAs( this, destination, expected );
		if ( saved == null || !IsOpen ) return false;
		owner.CloseDestination( destination );
		if ( !recovered ) return true;
		if ( !IsRecovered || ShaderGraphWindow.FindOpenGraph( destination ) != null )
			throw new IOException( "The copy was saved, but the destination is already open. Review both tabs before closing." );

		path = destination;
		Title = Path.GetFileNameWithoutExtension( path );
		if ( IsFunction ) preview.FunctionPath = path;
		savedFiles = saved;
		document.History.MarkSaved( version );
		// Edits made during the write still need their checkpoint.
		if ( !Dirty )
		{
			Recovery?.Clear();
			Recovery = null;
		}
		Changed?.Invoke();
		return true;
	}

	private Task<string> SaveCurrentVersion( long? reuseFromVersion = null )
	{
		var version = document.History.Version;
		if ( preparingSave is { IsCompleted: false } && preparingVersion == version ) return preparingSave;
		CancelPendingSave();
		preparingVersion = version;
		var shaderVersion = document.History.ShaderVersion;
		var unchanged = shaderVersion == savedShaderVersion || (reuseFromVersion.HasValue && savedOutput?.Version == reuseFromVersion);
		var reusable = !Publishing && unchanged && savedOutput?.CanReuse( savedFiles.Graph ) == true ? savedOutput : null;
		return preparingSave = SaveSnapshot( version, saveRequest, shaderVersion, reusable );
	}

	private async Task<string> SaveSnapshot( long version, long request, long shaderVersion, GraphAssets.SavedOutput reusable )
	{
		try
		{
			var (asset, output) = await GraphAssets.PrepareAsync( this, path, version, reusable );

			// A newer request can supersede preparation. Once replacement starts, wait for its
			// published revision before checking the next save against the file on disk.
			if ( Publishing ) await publishingSave;
			if ( request != saveRequest || !IsOpen ) return null;
			publishingSave = PublishSnapshot( asset, output, shaderVersion );
			return await publishingSave;
		}
		catch ( Exception ) when ( request != saveRequest || !IsOpen ) { return null; }
	}

	private async Task<string> PublishSnapshot( byte[] asset, GraphAssets.SavedOutput output, long shaderVersion )
	{
		await GraphAssets.PublishAsync( path, savedFiles, asset, output );
		if ( !IsOpen ) return null;
		savedFiles = output.Files;
		FunctionFileChanged = false;
		savedOutput = output.Cacheable;
		savedShaderVersion = shaderVersion;
		document.History.MarkSaved( output.Version );
		Changed?.Invoke();
		return savedFiles.Graph;
	}

	public void Save() => SaveDocument();

	private void SaveDocument( long? reuseFromVersion = null )
	{
		if ( Publishing ) throw new IOException( "The graph is being saved. Inspect its new revision before editing." );
		CancelPendingSave();
		if ( savedShaderVersion == document.History.ShaderVersion ) reuseFromVersion = savedOutput?.Version;
		var output = GraphAssets.Save( path, document, savedFiles, savedOutput, reuseFromVersion );
		savedFiles = output.Files;
		savedOutput = output.Cacheable;
		FunctionFileChanged = false;
		document.History.MarkSaved();
		savedShaderVersion = document.History.ShaderVersion;
		Changed?.Invoke();
	}

	internal void ShaderRebuilt( GraphAssets.FileRevision before, GraphAssets.FileRevision after )
	{
		if ( savedFiles != before ) return;
		savedFiles = after;
		savedOutput = null;
	}

	public string CurrentRevision => Dirty ? $"{session:N}/{document.History.Version}" : savedFiles.Graph;

	public GraphDocument Document => document;

	internal sealed record FunctionDraft( Guid Session, long Version, long InterfaceRevision, int Generation, GraphSnapshot Graph );

	// Only the requesting preview reads this snapshot. Its worker never retains the editing document.
	internal FunctionDraft CaptureFunctionDraft( FunctionDraft previous, bool replayingValues )
	{
		var version = document.History.ShaderVersion;
		var generation = GraphAssets.CompilerGeneration;
		var reuse = previous?.Session == session && previous.Generation == generation;
		if ( reuse && previous.Version == version && previous.InterfaceRevision == document.InterfaceRevision ) return previous;
		// An edit already forwarded to this request can be replayed on the generated material.
		// Unpublished changes, a new document or a compiler reload still require a fresh snapshot.
		if ( reuse && replayingValues && !ShaderChangePending && !InterfaceChangePending ) return previous;
		return new( session, version, document.InterfaceRevision, generation, new GraphSnapshot( document, reuse ? previous.Graph : null ) );
	}

	// MCP and export may overlap. Never mutate a published snapshot. Layout-only changes
	// advance the document's revision without changing any compiler inputs.
	internal IShaderGraph CaptureCompilerInput() => new WorkerGraph( CaptureSnapshot() );

	private GraphSnapshot CaptureSnapshot()
	{
		if ( compilerSnapshot == null || snapshotNodeRevision != document.NodeRevision ||
			compilerSnapshot.Surface != document.Surface || compilerSnapshot.FunctionInfo != document.FunctionInfo )
		{
			compilerSnapshot = new GraphSnapshot( document, compilerSnapshot );
			snapshotNodeRevision = document.NodeRevision;
		}
		return compilerSnapshot;
	}

	public string SaveRevision( string expected )
	{
		CheckRevision( expected );
		Save();
		return savedFiles.Graph;
	}

	internal string PendingEdit => document.History.Recording || view?.IsEditing == true || Inspector?.PendingText != null
		? "An editor gesture is in progress. Retry after it finishes." : null;

	internal void CheckRevision( string expected )
	{
		if ( PendingEdit is {} message ) throw new IOException( message );
		if ( expected != CurrentRevision ) throw new IOException( "The open graph changed. Inspect its current revision before editing." );
	}

	/// <summary>Publish a clean tab through the normal save worker. A draft stays in memory.</summary>
	internal async Task<string> ApplyEditAsync( string expected, GraphBatch batch )
	{
		if ( Dirty ) return ApplyEdit( expected, batch );

		var (edit, reuse) = BeginEdit( expected, batch );
		if ( edit == null )
		{
			await Task.Run( () => GraphAssets.CheckRevision( path, expected ) );
			return expected;
		}

		var rollback = document.History.CommitForSave();
		var saving = SaveCurrentVersion( reuse );
		// The canvas updates immediately. PublishSnapshot updates the tab once, without flashing a dirty marker.
		RefreshEdit( edit, true );
		try
		{
			return await saving ?? throw new IOException( "The save was superseded. Inspect the graph again." );
		}
		catch
		{
			// Never undo a user's subsequent edit or interrupt an active gesture.
			if ( IsOpen )
			{
				if ( Dirty && PendingEdit == null && rollback() ) RefreshEdit( edit, false );
				Changed?.Invoke();
			}
			throw;
		}
	}

	public string ApplyEdit( string expected, GraphBatch batch )
	{
		var save = !Dirty;
		var (edit, reuse) = BeginEdit( expected, batch );
		if ( edit == null )
		{
			if ( save ) GraphAssets.CheckRevision( path, expected );
			return CurrentRevision;
		}

		if ( save )
		{
			try { SaveDocument( reuse ); }
			catch { document.History.Cancel(); throw; }
		}
		else document.History.Commit();
		RefreshEdit( edit, true );
		if ( !save ) Changed?.Invoke();
		return CurrentRevision;
	}

	private (GraphHistory.Edit Edit, long? Reuse) BeginEdit( string expected, GraphBatch batch )
	{
		CheckRevision( expected );
		if ( !Dirty && Publishing ) throw new IOException( "The graph is being saved. Inspect its new revision before editing." );
		var history = document.History;
		var version = history.Version;
		var edit = batch.Begin( document, level );
		if ( edit == null ) return default;

		// A newly inserted texture can supply a function by name even without a wire.
		bool isolated = edit.InsertedRoots != null && !document.HasFunctionCalls &&
			savedOutput?.Shader != null && document.MaterialOutput != null;
		return (edit, isolated || edit.CanReuseShader ? version : null);
	}

	public Task<string> GenerateShaderSource()
	{
		var input = new CompilerInput( path, projectOnly: false );
		return Task.Run( () => input.GenerateExport( Path.ChangeExtension( path, ".shader" ) ) );
	}

	internal bool CanUndo => document.History.ActionNames.Undo != null;
	internal bool CanRedo => document.History.ActionNames.Redo != null;

	internal string ReplayRevision( string expected, bool forward )
	{
		CheckRevision( expected );
		if ( Publishing || preparingSave is { IsCompleted: false } )
			throw new IOException( "A save is in progress. Inspect the graph again when it finishes." );
		if ( forward ? !CanRedo : !CanUndo ) throw new InvalidOperationException( forward ? "Nothing to redo." : "Nothing to undo." );
		Replay( forward );
		return CurrentRevision;
	}

	public void Replay( bool forward )
	{
		if ( forward ? !CanRedo : !CanUndo ) return;
		if ( document.History.Replay( forward ) is not {} edit ) return;
		view?.RestoreCommentBounds();
		RefreshEdit( edit, forward );
		Changed?.Invoke();
	}

	internal void Commit( (string[] Before, string[] After)? selection = null )
	{
		if ( document.History.Commit( selection ) is not {} edit ) return;
		RefreshEdit( edit, true );
		Changed?.Invoke();
	}

	internal void Edit( string name, Action change, string node = null, string port = null, bool layoutOnly = false )
	{
		document.History.Begin( name, level, node, port, layoutOnly );
		try { change(); }
		catch { document.History.Cancel(); throw; }
		Commit();
	}

	private void RefreshEdit( GraphHistory.Edit edit, bool forward )
	{
		RefreshPreview( preview, edit );
		foreach ( var tile in visiblePreviews ) RefreshPreview( tile, edit );
		RefreshCanvas( edit, forward );
	}

	private void RefreshPreview( SurfacePreview preview, GraphHistory.Edit edit )
	{
		if ( edit.InstancesChanged && edit.AffectsShader ) preview.RefreshGraph();
		else if ( edit.Port == "Title" ) preview.RefreshTargetLabel();
		else if ( !edit.LayoutOnly )
		{
			if ( edit.PreviewBindings != null )
			{
				foreach ( var (node, port) in edit.PreviewBindings.Keys ) RefreshBinding( preview, node, port );
			}
			else if ( edit.IsParameterRename || edit.Port is "InputLabel" or "OutputLabel" ) preview.RefreshTargetLabel();
			else if ( edit.RepairsValue || edit.Port is "Slang" or "Name" or "IsAttribute" or "InputType" or "InputNames" or "FunctionOutputs" or "OutputType" or "PreviewChannel" ) preview.RefreshGraph();
			else if ( edit.ValueNode != null && document.FindNodeOrDefault( edit.ValueNode ) is {} model )
				RefreshBinding( preview, model, edit.Port );
			else preview.RefreshAfterEdit( edit );
		}
	}

	private void RefreshBinding( GraphNode model, string port )
	{
		RefreshBinding( preview, model, port );
		foreach ( var tile in visiblePreviews ) RefreshBinding( tile, model, port );
	}

	private void RefreshBinding( SurfacePreview preview, GraphNode model, string port )
	{
		if ( port == "Comment" && model.Kind == "Reroute" ) return;
		if ( port == "Step" && model.Kind == "SubgraphInput" ) return;
		if ( port is "MaterialGroup" or "FileSuffix" or "Control" or "Step" or "Range" && model.SupportsMaterialSettings ) return;
		var id = model.Id;
		var definition = document.Describe( model );
		if ( definition == null ) { preview.RefreshGraph(); return; }
		if ( definition.HasImage && port is (null or "Image" or "DefaultColor") )
		{
			if ( port == "DefaultColor" )
			{
				preview.SetDefaultColor( model );
				return;
			}
			if ( string.IsNullOrWhiteSpace( model.TextureName ) && preview.Target.Node == id ) preview.RefreshTargetLabel();
			_ = preview.SetImage( id );
			return;
		}
		if ( definition.Toggle is {} toggle && port == toggle.Name )
		{
			var enabled = model.Selected( toggle );
			if ( enabled.HasValue ) preview.SetValue( id, [enabled.Value ? 1 : 0], port );
			else preview.RefreshGraph();
		}
		else if ( definition.FindChoice( port ) is {} choice )
		{
			var index = choice.PreviewIndex( model );
			if ( choice.Preview == ChoicePreview.ImportOnly ) return;
			if ( index < 0 || choice.Preview == ChoicePreview.Declaration ) preview.RefreshGraph();
			else preview.SetValue( id, [index], port );
		}
		else RefreshNumericValue( preview, model, definition, port );
	}

	private void RefreshNumericValue( SurfacePreview preview, GraphNode model, NodeDefinition definition, string port )
	{
		var id = model.Id;
		try
		{
			if ( port == "Gradient" && model.Kind == "ColorRamp" ) preview.SetRamp( model );
			else if ( port == null ) preview.SetValue( id, model.Constant( definition.ConstantWidth ) );
			else
			{
				// Undo can remove a required override even if its displayed value stays the same.
				var input = definition.EditableInput( port );
				if ( input == null || (input.IsRequired && !model.HasOverride( input )) )
				{
					preview.RefreshGraph();
					return;
				}
				Span<float> values = stackalloc float[input.Width];
				model.ReadValues( input, values );
				preview.SetValue( id, values, port );
			}
		}
		catch ( Exception e ) when ( e is GraphCompileException or ArgumentException )
		{
			// Undo can restore malformed data or a socket removed by an external function edit. Keep the field repairable and revalidate the preview.
			preview.RefreshGraph();
		}
	}
}
