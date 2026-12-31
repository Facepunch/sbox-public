using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Editor.ModelDoc;

/// <summary>Keeps ModelDoc DOM edits and UI state separate so every edit is backed by a document transaction.</summary>
public sealed class ModelDocPresenter
{
	private ModelDocEditTransaction _continuousEdit;
	private ModelDocArchetypeCatalog _archetypes;
	private ModelDocDocument _document;
	private Kv3ObjectValue _clipboard;
	private readonly Dictionary<ModelDocDocument, ModelDocPresenter> _linkedPresenters = new();
	public bool IsDirty => Document?.HasUnsavedEdits == true || _linkedPresenters.Values.Any( x => x.IsDirty );
	public Func<ModelDocNode, ModelDocDocument> ResolveExternalDocument { get; set; }
	public Func<ModelDocNode, IReadOnlyList<ModelDocNode>> ResolvePrefabContents { get; set; }
	private IReadOnlyList<ModelDocDiagnostic> _loadDiagnostics = [];

	public ModelDocDocument Document => _document;
	public IReadOnlyList<ModelDocDiagnostic> Diagnostics => _document?.Diagnostics ?? _loadDiagnostics;
	public IReadOnlyList<ModelDocDiagnostic> AnalysisDiagnostics =>
		_document is null ? [] : ModelDocArchetypeAnalyzer.Analyze( _document, _archetypes );
	public ModelDocArchetypeCatalog Archetypes => _archetypes;
	public string SelectedPath { get; private set; }
	private string[] _selectedPaths = [];
	public IEnumerable<ModelDocNode> SelectedNodes => (_selectedPaths.Length == 0 ? new[] { SelectedPath } : _selectedPaths).Select( FindNode ).Where( x => x is not null );
	public bool IsLoaded => _document is not null;
	public bool HasErrors => Diagnostics.Any( x => x.Severity == ModelDocDiagnosticSeverity.Error );
	public bool CanSave => IsLoaded && !HasErrors;

	/// <summary>Editor services belonging to this document's window.</summary>
	public Func<string, IEnumerable<string>> ExternalSuggestions { get; set; }
	public Func<string[]> SourceMeshStreams { get; set; }
	public Action<string, Action<string>> PickRequested { get; set; }

	public event Action Changed;
	internal event Action PreviewChanged;
	public event Action<string> StatusChanged;

	public void SetArchetypes( ModelDocArchetypeCatalog archetypes )
	{
		_archetypes = archetypes;
		Changed?.Invoke();
	}

	public ModelDocPresenter()
	{
	}

	public ModelDocPresenter( ModelDocDocument document ) => Initialize( document );

	internal void Initialize( ModelDocDocument document )
	{
		_document = document ?? throw new ArgumentNullException( nameof( document ) );
		_loadDiagnostics = document.Diagnostics;
		SelectedPath = document.RootNode.Path;
		Changed?.Invoke();
	}

	public ModelDocLoadResult Load( string path )
	{
		CancelContinuousEdit();
		_linkedPresenters.Clear();
		_document = null;
		SelectedPath = null;
		_selectedPaths = [];

		if ( !IsSourceFile( path ) )
		{
			return SetLoadFailure( new InvalidDataException(
				$"Expected a source .vmdl, .vmdl_prefab or .vmodel_template file, but received '{System.IO.Path.GetFileName( path )}'." ) );
		}

		try
		{
			Initialize( ModelDocDocument.Load( path ) );

			if ( HasErrors )
				SetStatus( "Loaded with validation errors. Fix the listed issues before saving." );
			else
				SetStatus( $"Loaded {System.IO.Path.GetFileName( path )}." );

			return new ModelDocLoadResult( _document, _loadDiagnostics, null );
		}
		catch ( ModelDocDocumentException exception )
		{
			_loadDiagnostics = exception.Diagnostics;
			Changed?.Invoke();
			SetStatus( "This VMDL cannot be edited safely as a ModelDoc document." );
			return new ModelDocLoadResult( null, _loadDiagnostics, exception.Message );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or ArgumentException )
		{
			return SetLoadFailure( exception );
		}
	}

	internal static bool IsSourceFile( string path ) =>
		System.IO.Path.GetExtension( path )?.ToLowerInvariant() is ".vmdl" or ".vmdl_prefab" or ".vmodel_template";

	public ModelDocNode SelectedNode => FindNode( SelectedPath );

	/// <summary>Returns false when the path does not resolve, so callers can refresh instead of going quiet.</summary>
	public bool Select( string path ) => SelectMany( [path] );

	public bool SelectMany( IEnumerable<string> paths )
	{
		var selected = paths.Where( x => FindNode( x ) is not null ).Distinct().ToArray();
		if ( selected.Length == 0 ) return false;
		if ( _selectedPaths.SequenceEqual( selected ) ) return true;
		FinishContinuousEdit();
		_selectedPaths = selected;
		SelectedPath = selected[^1];
		Changed?.Invoke();
		return true;
	}

	public ModelDocPresenter GetNodePresenter( ModelDocNode node )
	{
		if ( FindNode( node.Path )?.Value == node.Value ) return this;
		var document = ResolveExternalDocument?.Invoke( node );
		if ( document is null ) return null;
		if ( !_linkedPresenters.TryGetValue( document, out var presenter ) )
		{
			presenter = new ModelDocPresenter( document )
			{
				ExternalSuggestions = ExternalSuggestions,
				PickRequested = PickRequested,
				ResolvePrefabContents = ResolvePrefabContents
			};
			presenter.SetArchetypes( _archetypes );
			presenter.Changed += () => Changed?.Invoke();
			presenter.PreviewChanged += () => PreviewChanged?.Invoke();
			presenter.StatusChanged += SetStatus;
			_linkedPresenters.Add( document, presenter );
		}
		return presenter;
	}

	internal IReadOnlyList<ModelDocNode> GetPrefabContents( ModelDocNode node ) =>
		ResolvePrefabContents?.Invoke( node ) ?? [];

	internal void ForgetExternalDocument( ModelDocDocument document )
	{
		if ( _linkedPresenters.Remove( document, out var presenter ) )
			presenter.CancelContinuousEdit();
	}

	public void DiscardChanges()
	{
		CancelContinuousEdit();
		Document?.ResetToSavedBaseline();
		foreach ( var presenter in _linkedPresenters.Values ) presenter.DiscardChanges();
	}

	public void AddNode( string serializedClass )
	{
		var parent = SelectedNode;
		if ( parent is null )
			return;

		Edit( $"Add {serializedClass}", document =>
		{
			var target = ResolveCreationParent( serializedClass );
			var created = document.CreateNode( serializedClass, target );
			if ( serializedClass == "LODGroup" )
				InitializeLod( created, target );
			else if ( created.Schema.Namespace == ModelDocNamespace.Bone )
				created.Rename( UniqueBoneName() );
			SelectedPath = created.Path;
		} );
	}

	// The compiler ties bones together by name, so a new one can't go without
	private string UniqueBoneName()
	{
		var taken = _document.RootNode.SelfAndDescendants()
			.Where( x => x.Schema?.Namespace == ModelDocNamespace.Bone )
			.Select( x => x.Name )
			.Concat( ExternalSuggestions?.Invoke( "MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME" ) ?? [] )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

		var name = "bone";
		for ( var i = 1; taken.Contains( name ); i++ )
			name = $"bone_{i}";

		return name;
	}

	internal IReadOnlyList<string> RenderMeshNames() =>
		Document is null ? [] : MeshReferenceNames().Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();

	// The name each render mesh is listed by, in document order
	private string[] MeshReferenceNames()
	{
		// Match GetAllRenderMeshNodesInDocument's fallback names for unnamed meshes.
		var unnamed = 0;
		return Document.RootNode.SelfAndDescendants()
			.Where( x => x.ClassName is "RenderMeshList" or "Prefab" )
			.SelectMany( x => x.ClassName == "Prefab" ? GetPrefabContents( x ) : x.Children )
			.SelectMany( x => x.SelfAndDescendants() )
			.Where( x => x.Schema is { } schema && Document.Schema.GetBaseChain( schema.ClassName )
				.Any( type => type.Namespace == ModelDocNamespace.RenderMesh || type.SerializedName is "Primitive" or "RenderPrimitiveMesh" ) )
			.Where( x => !x.TryGetMember( "disabled", out var value ) || value is not Kv3BooleanValue { Value: true } )
			.Select( x => x.Name.Length > 0 ? x.Name : $"unnamed_{++unnamed}" )
			.ToArray();
	}

	private void InitializeLod( ModelDocNode created, ModelDocNode parent )
	{
		var levels = parent.Children.Where( x => x.ClassName == "LODGroup" && !ReferenceEquals( x.Value, created.Value ) ).ToArray();

		// The compiler ignores a lone level, so the first one added arrives with LOD 0 ahead of it
		if ( levels.Length == 0 )
		{
			var first = _document.CreateNode( "LODGroup", parent );
			first.Reparent( parent, parent.Children.ToList().IndexOf( created ) );
			levels = [first];
		}

		var previous = levels.MaxBy( x => ModelDocKv3Read.Number( x, "switch_threshold" ) );
		created.SetMember( "switch_threshold", new Kv3DoubleValue( ModelDocKv3Read.Number( previous, "switch_threshold" ) + 50 ) );

		// The compiler ignores a lone level, then hides unassigned meshes as soon as a second exists.
		if ( previous.TryGetMember( "meshes", out var meshes ) && meshes is Kv3ArrayValue { Values.Count: > 0 } )
		{
			created.SetMember( "meshes", meshes.Clone() );
			return;
		}

		var all = new Kv3ArrayValue( RenderMeshNames().Select( name => new Kv3StringValue( name ) ) );
		if ( all.Values.Count == 0 )
			return;

		if ( levels.Length == 1 && !previous.TryGetMember( "meshes", out _ ) )
			previous.SetMember( "meshes", all.Clone() );
		created.SetMember( "meshes", all );
	}

	public void DeleteSelected()
	{
		var selected = SelectedNodes.Where( x => x.Parent is not null ).ToArray();
		var roots = selected.Where( x => !selected.Any( other => IsDescendantOf( x, other ) ) ).ToArray();
		if ( roots.Length == 0 ) return;
		var parent = roots[0].Parent;
		Edit( "Delete nodes", _ =>
		{
			foreach ( var node in roots ) node.Remove();
			SelectedPath = parent.Path;
		} );
	}

	public void DuplicateSelected()
	{
		var source = SelectedNode;
		if ( source?.Parent is not { } parent || !source.IsKnownClass )
		{
			SetStatus( "Only known non-root nodes can be duplicated safely." );
			return;
		}

		Edit( $"Duplicate {source.ClassName}", document =>
		{
			var duplicate = document.CreateNode( source.ClassName, parent );
			duplicate.Value.Members.Clear();
			foreach ( var member in source.Value.Members )
			{
				duplicate.Value.Members.Add( new Kv3Member( member.Name, member.Value.Clone() ) );
			}

			if ( source.TryGetMember( "name", out var nameValue ) && nameValue is Kv3StringValue name )
				duplicate.Rename( $"{name.Value}_copy" );
			else if ( source.TryGetMember( "node_name", out var nodeNameValue ) && nodeNameValue is Kv3StringValue nodeName )
				duplicate.Rename( $"{nodeName.Value}_copy" );

			document.Validate();
			SelectedPath = duplicate.Path;
		} );
	}

	public void CopyNode( ModelDocNode node )
	{
		if ( node is not { Value: Kv3ObjectValue value } )
			return;

		_clipboard = (Kv3ObjectValue)value.Clone();
		SetStatus( $"Copied {node.ClassName}." );
	}

	public void PasteAsChild( ModelDocPresenter destination = null )
	{
		if ( destination is not null && destination != this )
		{
			destination._clipboard = _clipboard;
			destination.PasteAsChild();
			return;
		}
		if ( _clipboard is null || SelectedNode is not { } parent )
		{
			SetStatus( "Copy a ModelDoc node before pasting." );
			return;
		}

		var className = _clipboard.Find( "_class" )?.Value as Kv3StringValue;
		if ( className is null || !_document.Schema.Nodes.Any( x => x.SerializedName == className.Value ) )
		{
			SetStatus( "The copied node is not a known ModelDoc class." );
			return;
		}

		Edit( $"Paste {className.Value}", document =>
		{
			var pasted = document.CreateNode( className.Value, ResolveCreationParent( className.Value ) );
			pasted.Value.Members.Clear();
			foreach ( var member in _clipboard.Members )
				pasted.Value.Members.Add( new Kv3Member( member.Name, member.Value.Clone() ) );
			SelectedPath = pasted.Path;
		} );
	}

	public void DeleteChildren()
	{
		if ( SelectedNode is not { } node || node.Children.Count == 0 )
		{
			SetStatus( "The selected node has no children." );
			return;
		}

		Edit( $"Delete children of {node.ClassName}", _ =>
		{
			foreach ( var child in node.Children.ToArray() )
				child.Remove();
			SelectedPath = node.Path;
		} );
	}

	public void CreateEveryValidChild()
	{
		if ( SelectedNode is not { } parent )
			return;

		var schemas = GetCreatableNodes().ToArray();
		if ( schemas.Length == 0 )
		{
			SetStatus( "No valid child nodes are available under the selected node." );
			return;
		}

		Edit( "Create valid children", document =>
		{
			foreach ( var schema in schemas )
				document.CreateNode( schema.SerializedName, parent );
		} );
	}

	public void RenameSelected( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) || SelectedNode is not { } node )
			return;

		Edit( $"Rename {node.ClassName}", _ =>
		{
			var meshes = MeshReferenceNames();
			node.Rename( name.Trim() );
			RenameMeshReferences( meshes, MeshReferenceNames() );
		} );
	}

	// LOD groups and body groups list their meshes by name, and naming a mesh renumbers the unnamed ones after it
	private void RenameMeshReferences( string[] before, string[] after )
	{
		var renamed = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < before.Length; i++ )
		{
			if ( before[i] != after[i] )
				renamed.TryAdd( before[i], after[i] );
		}

		if ( renamed.Count == 0 )
			return;

		foreach ( var list in _document.RootNode.SelfAndDescendants() )
		{
			if ( !list.TryGetMember( "meshes", out var value ) || value is not Kv3ArrayValue meshes ||
				!meshes.Values.Any( x => x is Kv3StringValue mesh && renamed.ContainsKey( mesh.Value ) ) )
				continue;

			list.SetMember( "meshes", new Kv3ArrayValue( meshes.Values.Select( x =>
				x is Kv3StringValue mesh && renamed.TryGetValue( mesh.Value, out var name ) ? new Kv3StringValue( name ) : x ) ) );
		}
	}

	public void GroupSelected( string name ) => TryGroupSelected( name );

	internal bool TryGroupSelected( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) || SelectedNode?.Parent is not { } parent )
			return false;

		var nodes = SelectedSiblings( parent );
		if ( nodes.Length == 0 )
			return false;

		ModelDocNode folder = null;
		Edit( "Group nodes", document =>
		{
			var index = parent.Children.ToList().IndexOf( nodes[0] );
			folder = document.CreateFolder( name.Trim(), parent );
			folder.Reparent( parent, index );
			foreach ( var node in nodes )
				node.Reparent( folder );
			SelectedPath = folder.Path;
		} );
		return folder is not null && folder.Equals( SelectedNode );
	}

	private ModelDocNode[] SelectedSiblings( ModelDocNode parent )
	{
		var selected = SelectedNodes.ToHashSet();
		var nodes = parent.Children.Where( selected.Contains ).ToArray();
		if ( nodes.Length == selected.Count )
			return nodes;

		SetStatus( "Select nodes under the same parent to group them." );
		return [];
	}

	internal bool TryDropSelectionInFolder( ModelDocNode dragged, ModelDocNode folder )
	{
		if ( folder.ClassName != "Folder" || !SelectedNodes.Contains( dragged ) || !SelectedNodes.Skip( 1 ).Any() )
			return false;

		var nodes = SelectedSiblings( dragged.Parent );
		if ( nodes.Length == 0 || nodes.Any( x => !GetReparentTargets( x ).Contains( folder ) ) )
			return true;

		Edit( "Move nodes into folder", _ =>
		{
			foreach ( var node in nodes )
				node.Reparent( folder );
			SelectedPath = folder.Path;
		} );
		return true;
	}

	public IEnumerable<ModelDocNode> GetReparentTargets( ModelDocNode selected = null )
	{
		selected ??= SelectedNode;
		// A path alone is not an identity: another window can have a different node at that path.
		if ( selected?.Schema is null || selected.Parent is null || !selected.Equals( FindNode( selected.Path ) ) )
			return [];

		return _document.RootNode.SelfAndDescendants()
			.Where( target => !ReferenceEquals( target.Value, selected.Value )
				&& !IsDescendantOf( target, selected )
				&& IsParentAllowed( target, selected.Schema ) )
			.OrderBy( x => x.Path, StringComparer.Ordinal );
	}

	internal void MoveBeside( ModelDocNode node, ModelDocNode target, bool after )
	{
		if ( target?.Parent is not { } parent || node.Equals( target ) ||
			!GetReparentTargets( node ).Contains( parent ) )
			return;

		// Reparent removes the source before inserting at the requested index.
		var siblings = parent.Children.ToList();
		var oldIndex = siblings.IndexOf( node );
		var index = siblings.IndexOf( target ) + (after ? 1 : 0);
		if ( oldIndex >= 0 && oldIndex < index )
			index--;

		if ( index != oldIndex )
			MoveNode( node, parent, index );
	}

	public void ReparentSelected( string parentPath )
	{
		var node = SelectedNode;
		var parent = FindNode( parentPath );
		if ( node?.Parent is null || parent is null )
			return;

		MoveNode( node, parent, -1 );
	}

	private void MoveNode( ModelDocNode node, ModelDocNode parent, int index )
	{
		Edit( $"Move {node.ClassName}", _ =>
		{
			node.Reparent( parent, index );
			SelectedPath = node.Path;
		} );
	}

	public void SetNodeProperty( ModelDocNode node, string name, Kv3Value value )
	{
		if ( node is not null && FindNode( node.Path )?.Value != node.Value )
		{
			GetNodePresenter( node )?.SetNodeProperty( node, name, value );
			return;
		}
		if ( node is null || _document is null )
			return;

		_continuousEdit ??= _document.BeginEdit( $"Edit {name}" );
		node.SetMember( name, value.Clone() );
		PreviewChanged?.Invoke();
	}

	/// <summary>Replaces every member of a node except its children, used by the KV3 text editor.</summary>
	public bool SetNodeMembers( ModelDocNode node, Kv3ObjectValue value )
	{
		if ( node is null || value is null || _document is null )
			return false;

		FinishContinuousEdit();

		try
		{
			using var edit = _document.BeginEdit( "Edit KV3" );

			if ( value.Find( "_class" )?.Value is Kv3StringValue serializedClass )
				node.SetClass( serializedClass.Value );

			foreach ( var member in node.Members.Select( x => x.Name ).Distinct().ToArray() )
			{
				if ( member is "_class" or "children" )
					continue;

				node.RemoveMember( member, true );
			}

			foreach ( var member in value.Members )
			{
				if ( member.Name is "_class" or "children" )
					continue;

				node.SetMember( member.Name, member.Value.Clone() );
			}

			edit.Commit();
		}
		catch ( ModelDocEditException exception )
		{
			SetStatus( exception.Message );
			return false;
		}

		NotifyExternalEdit( $"Edited {node.ClassName}." );
		return true;
	}

	public void FinishContinuousEdit()
	{
		foreach ( var presenter in _linkedPresenters.Values ) presenter.FinishContinuousEdit();
		if ( _continuousEdit is null )
			return;

		_continuousEdit.Commit();
		_continuousEdit = null;
		Changed?.Invoke();
		SetStatus( "Edited preview helper." );
	}

	public void CancelContinuousEdit()
	{
		foreach ( var presenter in _linkedPresenters.Values ) presenter.CancelContinuousEdit();
		if ( _continuousEdit is null )
			return;

		_continuousEdit.Dispose();
		_continuousEdit = null;
		PreviewChanged?.Invoke();
	}

	public bool Save( bool includeRoot = false, string firstSavePath = null )
	{
		FinishContinuousEdit();

		if ( !CanSave )
		{
			SetStatus( "Save is disabled while ModelDoc diagnostics contain errors." );
			return false;
		}

		// Read and validate every destination before publishing any of them.
		var targets = _linkedPresenters.Values.Where( x => x.IsDirty ).ToList();
		if ( includeRoot || firstSavePath is not null || Document.HasUnsavedEdits || targets.Count == 0 )
			targets.Add( this );
		var savedCount = 0;
		try
		{
			foreach ( var target in targets )
			{
				if ( !target.CanSave )
					throw new InvalidOperationException( $"'{target.Document?.SourcePath}' contains validation errors." );

				target.Document.EnsureSourceUnchanged();
			}

			foreach ( var target in targets )
			{
				if ( target == this && firstSavePath is not null && string.IsNullOrEmpty( Document.SourcePath ) )
					Document.Save( firstSavePath );
				else
					target.Document.Save();
				savedCount++;
			}

			Changed?.Invoke();
			SetStatus( "Saved managed ModelDoc source." );
			return true;
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or InvalidOperationException )
		{
			if ( savedCount > 0 )
				Changed?.Invoke();

			SetStatus( savedCount == 0 ? $"Save failed: {exception.Message}"
				: $"Saved {savedCount} of {targets.Count} files. Save failed: {exception.Message}" );
			return false;
		}
	}

	public bool Undo()
	{
		FinishContinuousEdit();

		if ( _document?.CanUndo != true )
			return false;

		_document.Undo();
		EnsureSelection();
		NotifyExternalEdit( $"Undid {_document.RedoDescription}." );
		return true;
	}

	public bool Redo()
	{
		FinishContinuousEdit();

		if ( _document?.CanRedo != true )
			return false;

		_document.Redo();
		EnsureSelection();
		NotifyExternalEdit( $"Redid {_document.UndoDescription}." );
		return true;
	}

	public void NotifyExternalEdit( string message )
	{
		PreviewChanged?.Invoke();
		Changed?.Invoke();
		SetStatus( message );
	}

	public void ReportStatus( string message ) => SetStatus( message );

	public void FixArchetypePropData() =>
		ApplyAnalysisFix( ModelDocArchetypeFixes.FixPropData, "Fixed archetype prop_data." );

	public void FixArchetypeAttachment() =>
		ApplyAnalysisFix( ModelDocArchetypeFixes.FixAttachment, "Fixed archetype attachment." );

	public void FixArchetypeEyes() =>
		ApplyAnalysisFix( ModelDocArchetypeFixes.FixEyes, "Fixed archetype eye data." );

	public IEnumerable<ModelDocNodeSchema> GetCreatableNodes()
	{
		var parent = SelectedNode;
		if ( _document is null || parent is null )
			return [];

		return _document.Schema.Nodes
			.Where( x => IsCreatable( x ) && IsParentAllowed( parent, x ) )
			.OrderBy( x => x.Namespace )
			.ThenBy( x => x.SerializedName, StringComparer.Ordinal );
	}

	internal IEnumerable<ModelDocNodeSchema> GetCommonChildren()
	{
		if ( SelectedNode is not { } parent )
			return [];

		string[] preferred = parent.ClassName switch
		{
			"RootNode" => ["RenderMeshList", "MaterialGroupList", "PhysicsShapeList", "AttachmentList"],
			"PhysicsShapeList" => ["PhysicsShapeBox", "PhysicsShapeSphere", "PhysicsShapeCapsule", "PhysicsHullFromRender"],
			"RenderMeshList" => ["RenderMeshFile", "RenderPrimitiveBox", "RenderPrimitiveSphere"],
			_ => []
		};

		var priorities = preferred.Select( ( name, index ) => (name, index) ).ToDictionary( x => x.name, x => x.index );
		var existing = parent.Children.Select( x => x.ClassName ).ToHashSet();
		return GetCreatableNodes()
			.Where( x => x.SerializedName != "Folder" && (x.SerializedName != "DefaultMaterialGroup" || !existing.Contains( x.SerializedName )) )
			.OrderByDescending( x => existing.Contains( x.SerializedName ) )
			.ThenBy( x => priorities.GetValueOrDefault( x.SerializedName, int.MaxValue ) )
			.Take( 4 );
	}

	public IEnumerable<ModelDocNodeSchema> GetSearchableNodes() =>
		_document?.Schema.Nodes.Where( IsCreatable ).OrderBy( x => x.SerializedName ) ?? Enumerable.Empty<ModelDocNodeSchema>();

	private bool IsCreatable( ModelDocNodeSchema schema ) =>
		!schema.NotCreatedInEditor &&
		schema.Description?.StartsWith( "OBSOLETE", StringComparison.OrdinalIgnoreCase ) != true &&
		schema.CreationBehavior switch
		{
			ModelDocNodeCreationBehavior.Standard => true,
			ModelDocNodeCreationBehavior.OmnipresentSingleton => !_document.RootNode.SelfAndDescendants().Any( x => x.ClassName == schema.SerializedName ),
			_ => false
		};

	private ModelDocNode ResolveCreationParent( string serializedClass )
	{
		if ( !_document.Schema.TryGetBySerializedName( serializedClass, out var schema ) )
			throw new InvalidOperationException( $"Unknown node class '{serializedClass}'." );
		for ( var parent = SelectedNode; parent is not null; parent = parent.Parent )
			if ( IsParentAllowed( parent, schema ) ) return parent;
		var existing = _document.RootNode.SelfAndDescendants().FirstOrDefault( x => IsParentAllowed( x, schema ) );
		if ( existing is not null ) return existing;
		// The lists and the skeleton exist once per document, so a child that needs one brings it along.
		var container = _document.Schema.Nodes.FirstOrDefault( x =>
			x.CreationBehavior == ModelDocNodeCreationBehavior.OmnipresentSingleton &&
			_document.Schema.GetBaseChain( schema.ClassName ).Any( child => child.ValidParents?.Contains( x.SerializedName ) == true ) &&
			IsParentAllowed( _document.RootNode, x ) );
		if ( container is not null ) return _document.CreateNode( container.SerializedName, _document.RootNode );
		throw new InvalidOperationException( $"Select a valid parent for {serializedClass}." );
	}

	private void Edit( string description, Action<ModelDocDocument> edit )
	{
		if ( _document is null )
			return;

		FinishContinuousEdit();

		try
		{
			_document.ExecuteEdit( description, edit );
			_selectedPaths = [];
			NotifyExternalEdit( description );
		}
		catch ( ModelDocEditException exception )
		{
			EnsureSelection();
			Changed?.Invoke();
			SetStatus( exception.Message );
		}
		catch ( Exception exception ) when ( exception is InvalidOperationException or ArgumentException )
		{
			EnsureSelection();
			Changed?.Invoke();
			SetStatus( $"Could not {description.ToLowerInvariant()}: {exception.Message}" );
		}
	}

	private ModelDocLoadResult SetLoadFailure( Exception exception )
	{
		_loadDiagnostics =
		[
			new ModelDocDiagnostic( ModelDocDiagnosticSeverity.Error, "LoadFailed", "$", exception.Message )
		];
		Changed?.Invoke();
		SetStatus( "Could not load this VMDL. Inspect the diagnostics for details." );
		return new ModelDocLoadResult( null, _loadDiagnostics, exception.Message );
	}

	private bool IsParentAllowed( ModelDocNode parent, ModelDocNodeSchema childSchema )
	{
		while ( parent?.Schema?.ClassName == "CModelDocFolder" ) parent = parent.Parent;
		if ( parent is null ) return false;
		if ( parent.Schema?.AllowsChildrenOfAnyType == true )
			return true;

		IReadOnlyList<string> allowedParents = null;
		foreach ( var candidate in _document.Schema.GetBaseChain( childSchema.ClassName ) )
		{
			if ( candidate.ValidParents is not { Count: > 0 } )
				continue;

			allowedParents = candidate.ValidParents;
			break;
		}
		if ( allowedParents is null || allowedParents.Count == 0 )
			return false;

		if ( parent.Schema is null )
			return allowedParents.Contains( parent.ClassName, StringComparer.Ordinal );

		return _document.Schema.GetBaseChain( parent.Schema.ClassName )
			.Any( candidate => allowedParents.Contains( candidate.SerializedName, StringComparer.Ordinal ) );
	}

	public ModelDocNode FindNode( string path )
	{
		if ( _document is null || string.IsNullOrEmpty( path ) )
			return null;

		return _document.RootNode.SelfAndDescendants().FirstOrDefault( x => string.Equals( x.Path, path, StringComparison.Ordinal ) );
	}

	private static bool IsDescendantOf( ModelDocNode node, ModelDocNode ancestor )
	{
		for ( var parent = node.Parent; parent is not null; parent = parent.Parent )
		{
			if ( ReferenceEquals( parent.Value, ancestor.Value ) )
				return true;
		}

		return false;
	}

	private void EnsureSelection()
	{
		_selectedPaths = [];
		if ( FindNode( SelectedPath ) is null && _document is not null )
			SelectedPath = _document.RootNode.Path;
	}

	private void SetStatus( string message ) => StatusChanged?.Invoke( message );

	private void ApplyAnalysisFix(
		Func<ModelDocDocument, ModelDocArchetypeCatalog, bool> fix,
		string status )
	{
		if ( _document is null || !fix( _document, _archetypes ) )
			return;

		EnsureSelection();
		NotifyExternalEdit( status );
	}

}

public readonly record struct ModelDocLoadResult(
	ModelDocDocument Document,
	IReadOnlyList<ModelDocDiagnostic> Diagnostics,
	string ErrorMessage )
{
	public bool Succeeded => Document is not null;
}

public readonly record struct ModelDocProperty(
	string Name,
	string DisplayName,
	string GroupName,
	string HelpText,
	Kv3Value Value,
	ModelDocAttributeSchema Attribute,
	bool IsEditable,
	string Text,
	string ReadOnlyReason,
	IReadOnlyList<string> SuggestedValues,
	IReadOnlyList<ModelDocPropertyPreset> Presets,
	IReadOnlyList<string> AssetExtensions,
	bool HasRange,
	double Minimum,
	double Maximum );

public readonly record struct ModelDocPropertyPreset( string Label, string Value );

public static class ModelDocPropertyAdapter
{
	private readonly record struct CustomPropertyMetadata(
		string DisplayName,
		string GroupName,
		string HelpText,
		string[] AssetExtensions );

	private static readonly IReadOnlyDictionary<string, string[]> s_assetExtensions =
		new Dictionary<string, string[]>( StringComparer.Ordinal )
		{
			["MODELDOC_ATTRIBUTE_SUBTYPE_GEOMETRY_CACHE_FILENAME"] = ["abc"],
			["MODELDOC_ATTRIBUTE_SUBTYPE_MESH_FILENAME"] = ["fbx", "dmx", "obj", "gltf", "glb"],
			["MODELDOC_ATTRIBUTE_SUBTYPE_PREFAB_MODELDOC_NAME"] = ["vmdl"],
			["MODELDOC_ATTRIBUTE_SUBTYPE_TEMPLATE_MODELDOC_NAME"] = ["vmdl"],
			["TOOLATTR_SUBTYPE_MATERIAL_RESOURCE_NAME"] = ["vmat"],
			["TOOLATTR_SUBTYPE_MODEL_RESOURCE_NAME"] = ["vmdl"]
		};

	private static readonly IReadOnlyDictionary<string, CustomPropertyMetadata> s_customProperties =
		new Dictionary<string, CustomPropertyMetadata>( StringComparer.Ordinal )
		{
			["model_archetype"] = new( "Preset", "Model", "Fills the node tree with the nodes this kind of asset needs, and checks they stay present.", [] ),
			["global_default_material"] = new( "Global Default Material", null, "Material used for every mesh that has no remap.", ["vmat"] ),
			["animation_graph_name"] = new( "Animation Graph", "Model", "The default animation graph for this model.", ["ag"] ),
			["skeleton_name"] = new( "Skeleton", "Model", "The skeleton this model's animation is authored against.", ["skel"] ),
			["auto_simplify_mode"] = new( "", "Auto Simplify", "", [] ),
			["auto_reduction"] = new( "", "Auto Simplify", "", [] ),
			["auto_max_error"] = new( "", "Auto Simplify", "", [] ),
			["auto_regularize"] = new( "", "Auto Simplify", "", [] ),
			["auto_lock_border_vertices"] = new( "", "Auto Simplify", "", [] ),
			["auto_permissive_simplification"] = new( "", "Auto Simplify", "", [] ),
			["auto_protect_uv_seams"] = new( "", "Auto Simplify", "", [] ),
			["auto_prune_isolated_components"] = new( "", "Auto Simplify", "", [] ),
			["auto_strip_vertex_color"] = new( "", "Auto Simplify", "", [] ),
			["auto_material_culling_enabled"] = new( "", "Auto Simplify", "", [] )
		};

	// The root writes these even when empty, so they can be picked before they're set
	private static readonly string[] s_rootMembers = ["model_archetype", "animation_graph_name", "skeleton_name"];

	// Native flags the LOD settings NoUi because its LOD panel edits them; here the sheet is that panel.
	private static readonly string[] s_lodGroupMembers =
	[
		"switch_threshold",
		"auto_simplify_mode",
		"auto_reduction",
		"auto_max_error",
		"auto_regularize",
		"auto_lock_border_vertices",
		"auto_permissive_simplification",
		"auto_protect_uv_seams",
		"auto_prune_isolated_components",
		"auto_strip_vertex_color",
		"auto_material_culling_enabled"
	];

	// Native constructors and custom transfers supply defaults outside the attribute schema.
	private static readonly IReadOnlyDictionary<(string ClassName, string Member), Kv3Value> s_customDefaults =
		new Dictionary<(string, string), Kv3Value>
		{
			[("DefaultMaterialGroup", "use_global_default")] = new Kv3BooleanValue( false ),
			[("DefaultMaterialGroup", "global_default_material")] = new Kv3StringValue( "" ),
			[("DefaultMaterialGroup", "remaps")] = new Kv3ArrayValue(),
			[("MaterialGroup", "remaps")] = new Kv3ArrayValue(),
			[("BodyGroupChoice", "meshes")] = new Kv3ArrayValue(),
			[("LODGroup", "meshes")] = new Kv3ArrayValue(),
			[("LODGroupAll", "meshes")] = new Kv3ArrayValue(),
			[("PhysicsMeshFile", "import_filter")] = new Kv3ObjectValue(),
			[("PhysicsHullFile", "import_filter")] = new Kv3ObjectValue(),
			[("PhysicsHullFile", "faceMergeAngle")] = new Kv3DoubleValue( 10 ),
			[("PhysicsHullFromRender", "faceMergeAngle")] = new Kv3DoubleValue( 20 ),
			[("PhysicsHullFromRender", "maxHullVertices")] = new Kv3IntValue( 32 )
		};

	// Names these members hold, for members whose schema entry has no name subtype of its own.
	private static readonly IReadOnlyDictionary<string, string> s_subtypeOverrides =
		new Dictionary<string, string>( StringComparer.Ordinal )
		{
			["target_morph_control"] = "MODELDOC_ATTRIBUTE_SUBTYPE_MORPH_CHANNEL_NAME",
			["original_bone_name"] = "MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME"
		};

	/// <summary>The name subtype a member holds, from its schema or the overrides for untyped name members.</summary>
	public static string GetSubtype( ModelDocAttributeSchema attribute, string name )
	{
		if ( !string.IsNullOrEmpty( attribute?.SubTypeToken ) )
			return attribute.SubTypeToken;

		return s_subtypeOverrides.GetValueOrDefault( name ?? "" ) ?? "";
	}

	/// <summary>
	/// What a member shows while the file leaves it out. Nothing is written until someone edits it.
	/// </summary>
	public static bool TryGetDisplayDefault( ModelDocNode node, string name, out Kv3Value value )
	{
		value = null;
		if ( node?.Schema is null || string.IsNullOrEmpty( name ) )
			return false;

		if ( s_customDefaults.TryGetValue( (node.ClassName, name), out var constructed ) )
		{
			value = constructed.Clone();
			return true;
		}

		var attribute = ModelDocSchemaData.Instance.GetInheritedAttributes( node.Schema.ClassName )
			.LastOrDefault( x => x.SerializedName == name );

		if ( attribute is null || attribute.Flags.HasFlag( ModelDocAttributeFlags.NoAutoSerialize ) )
			return false;

		return ModelDocKv3Bridge.TryGetDisplayDefault( attribute, out value );
	}

	private static IEnumerable<Kv3Member> GetDisplayDefaults( ModelDocNode node )
	{
		if ( node.Schema is null )
			yield break;

		var names = ModelDocSchemaData.Instance.GetInheritedAttributes( node.Schema.ClassName )
			.Select( x => x.SerializedName )
			.Concat( s_customDefaults.Keys.Where( x => x.ClassName == node.ClassName ).Select( x => x.Member ) )
			.Distinct( StringComparer.Ordinal );

		foreach ( var name in names )
		{
			if ( TryGetDisplayDefault( node, name, out var value ) )
				yield return new Kv3Member( name, value );
		}
	}

	public static IReadOnlyList<ModelDocProperty> GetProperties(
		ModelDocDocument document,
		ModelDocNode node,
		ModelDocArchetypeCatalog archetypes,
		Func<string, IEnumerable<string>> externalSuggestions = null )
	{
		if ( node is null || node.IsLegacyAnimation )
			return [];

		var attributes = node.Schema is null
			? new Dictionary<string, ModelDocAttributeSchema>( StringComparer.Ordinal )
			: ModelDocSchemaData.Instance.GetInheritedAttributes( node.Schema.ClassName )
				.GroupBy( x => x.SerializedName, StringComparer.Ordinal )
				.ToDictionary( x => x.Key, x => x.Last(), StringComparer.Ordinal );

		var properties = new List<ModelDocProperty>();
		var defaults = node.Parent is null
			? GetDisplayDefaults( node ).Concat( s_rootMembers.Select( x => new Kv3Member( x, new Kv3StringValue( "" ) ) ) )
			: GetDisplayDefaults( node );
		var members = node.Members.Concat( defaults.Where( x => !node.TryGetMember( x.Name, out _ ) ) )
			.GroupBy( x => x.Name ).Select( x => x.Last() );
		var isLodGroup = node.ClassName == "LODGroup";
		if ( isLodGroup )
			members = members.OrderBy( x => Array.IndexOf( s_lodGroupMembers, x.Name ) );

		foreach ( var member in members )
		{
			// Still written for compat, but s&box has no entities to pick and the legacy graph and base model are read-only.
			if ( member.Name is "_class" or "children" or "primary_associated_entity" or "anim_graph_name" or "base_model_name" )
				continue;

			attributes.TryGetValue( member.Name, out var attribute );
			if ( attribute?.Flags.HasFlag( ModelDocAttributeFlags.NoUi ) == true && !(isLodGroup && s_lodGroupMembers.Contains( member.Name )) )
				continue;

			s_customProperties.TryGetValue( member.Name, out var custom );
			var displayName = attribute?.DisplayName;
			if ( string.IsNullOrWhiteSpace( displayName ) )
				displayName = string.IsNullOrWhiteSpace( custom.DisplayName )
					? GetDisplayName( member.Name )
					: custom.DisplayName;

			var helpText = string.IsNullOrWhiteSpace( attribute?.HelpText ) ? custom.HelpText : attribute.HelpText;
			var text = "";
			var reason = "";
			var editable = TryFormatEditableValue( member.Value, out text, out reason );

			var assetExtensions = GetAssetExtensions( attribute, custom );
			var suggestions = member.Name == "model_archetype" && member.Value is Kv3StringValue
				? archetypes?.Archetypes.Select( x => x.Id ).ToArray() ?? []
				: GetSuggestedValues( document, GetSubtype( attribute, member.Name ), member.Value, externalSuggestions );
			var presets = GetPresets( attribute, member.Name );
			var hasRange = TryGetRange( attribute, out var minimum, out var maximum );
			properties.Add( new ModelDocProperty(
				member.Name,
				displayName,
				custom.GroupName,
				helpText,
				member.Value,
				attribute,
				editable,
				text,
				reason,
				suggestions,
				presets,
				assetExtensions,
				hasRange,
				minimum,
				maximum ) );
		}

		return properties;
	}

	public static string GetDisplayName( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return "";

		var builder = new StringBuilder( name.Length + 8 );
		for ( var i = 0; i < name.Length; i++ )
		{
			var character = name[i];
			if ( character is '_' or '-' )
			{
				if ( builder.Length > 0 && builder[^1] != ' ' )
					builder.Append( ' ' );
				continue;
			}

			if ( i > 0 &&
				char.IsUpper( character ) &&
				(char.IsLower( name[i - 1] ) ||
					char.IsDigit( name[i - 1] ) ||
					char.IsUpper( name[i - 1] ) && i + 1 < name.Length && char.IsLower( name[i + 1] )) &&
				builder.Length > 0 &&
				builder[^1] != ' ' )
			{
				builder.Append( ' ' );
			}

			builder.Append( character );
		}

		return string.Join( " ",
			builder.ToString()
				.Split( ' ', StringSplitOptions.RemoveEmptyEntries )
				.Select( word => word.All( char.IsUpper ) ? word : char.ToUpperInvariant( word[0] ) + word[1..].ToLowerInvariant() ) );
	}

	private static bool TryFormatEditableValue( Kv3Value value, out string text, out string reason )
	{
		reason = "";
		switch ( value )
		{
			case Kv3BooleanValue boolean:
				text = boolean.Value ? "true" : "false";
				return true;
			case Kv3IntValue integer:
				text = integer.Value.ToString( CultureInfo.InvariantCulture );
				return true;
			case Kv3UIntValue unsignedInteger:
				text = unsignedInteger.Value.ToString( CultureInfo.InvariantCulture );
				return true;
			case Kv3DoubleValue number:
				text = number.Value.ToString( "R", CultureInfo.InvariantCulture );
				return true;
			case Kv3StringValue stringValue:
				text = stringValue.Value;
				return true;
			case Kv3ArrayValue array:
				return TryFormatArray( array, out text, out reason );
			case Kv3TypedValue typed when typed.Value is not (Kv3TypedValue or Kv3ObjectValue or Kv3ArrayValue):
				return TryFormatEditableValue( typed.Value, out text, out reason );
			default:
				text = $"<{value.Kind}>";
				reason = $"Unsupported {value.Kind} values are read-only to preserve their data.";
				return false;
		}
	}

	private static bool TryFormatArray( Kv3ArrayValue array, out string text, out string reason )
	{
		reason = "";
		if ( array.Values.Count == 0 )
		{
			text = "[]";
			reason = "Empty arrays are read-only until their schema element type is exposed.";
			return false;
		}

		if ( array.Values.All( x => x is Kv3BooleanValue ) )
			text = JsonSerializer.Serialize( array.Values.Cast<Kv3BooleanValue>().Select( x => x.Value ) );
		else if ( array.Values.All( x => x is Kv3IntValue ) )
			text = JsonSerializer.Serialize( array.Values.Cast<Kv3IntValue>().Select( x => x.Value ) );
		else if ( array.Values.All( x => x is Kv3UIntValue ) )
			text = JsonSerializer.Serialize( array.Values.Cast<Kv3UIntValue>().Select( x => x.Value ) );
		else if ( array.Values.All( x => x is Kv3DoubleValue ) )
			text = JsonSerializer.Serialize( array.Values.Cast<Kv3DoubleValue>().Select( x => x.Value ) );
		else if ( array.Values.All( x => x is Kv3StringValue ) )
			text = JsonSerializer.Serialize( array.Values.Cast<Kv3StringValue>().Select( x => x.Value ) );
		else
		{
			text = $"<{array.Values.Count} complex values>";
			reason = "Mixed or complex arrays are read-only to preserve their data.";
			return false;
		}

		return true;
	}

	private static IReadOnlyList<string> GetAssetExtensions(
		ModelDocAttributeSchema attribute,
		CustomPropertyMetadata custom )
	{
		if ( attribute is not null && s_assetExtensions.TryGetValue( attribute.SubTypeToken, out var extensions ) )
			return extensions;

		return custom.AssetExtensions ?? [];
	}

	private static IReadOnlyList<ModelDocPropertyPreset> GetPresets( ModelDocAttributeSchema attribute, string name )
	{
		if ( attribute?.SubTypeToken == "MODELDOC_ATTRIBUTE_SUBTYPE_IMPORT_SCALE" )
		{
			return
			[
				new ModelDocPropertyPreset( "Inches", "1" ),
				new ModelDocPropertyPreset( "Feet", "12" ),
				new ModelDocPropertyPreset( "Meters", "39.37" ),
				new ModelDocPropertyPreset( "Centimeters", "0.3937" ),
				new ModelDocPropertyPreset( "Millimeters", "0.03937" )
			];
		}

		if ( attribute is null )
			return [];

		return name switch
		{
			"fadetime" => [new ModelDocPropertyPreset( "Default", "-1" ), new ModelDocPropertyPreset( "Never", "0" )],
			"mass_override" => [new ModelDocPropertyPreset( "Auto", "0" )],
			"maxHullVertices" or "maxMeshVertices" => [new ModelDocPropertyPreset( "Unlimited", "0" )],
			_ => []
		};
	}

	private static IReadOnlyList<string> GetSuggestedValues(
		ModelDocDocument document,
		string subtype,
		Kv3Value currentValue,
		Func<string, IEnumerable<string>> externalSuggestions )
	{
		if ( document is null || string.IsNullOrEmpty( subtype ) || currentValue is not Kv3StringValue )
			return [];

		var values = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var name in GetDocumentNames( document, subtype ) )
			AddNonEmpty( values, name );

		foreach ( var name in externalSuggestions?.Invoke( subtype ) ?? [] )
			AddNonEmpty( values, name );

		var sorted = values.OrderBy( x => x, StringComparer.OrdinalIgnoreCase ).ToList();

		// The world, which only a joint's parent can attach to.
		if ( subtype == "MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_JOINT_PARENT" )
			sorted.Insert( 0, "!fixed" );

		return sorted;
	}

	private static IEnumerable<string> GetDocumentNames( ModelDocDocument document, string subtype )
	{
		foreach ( var node in document.RootNode.SelfAndDescendants() )
		{
			switch ( subtype )
			{
				// Physics bodies are made per bone from the shapes parented to it; the unnamed root body is the empty name.
				case "MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_BODY_NAME" or "MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_JOINT_PARENT":
					if ( IsA( node, "CModelDocBasePhysicsShape" ) && node.TryGetMember( "parent_bone", out var bone ) && bone is Kv3StringValue boneName )
						yield return boneName.Value;
					break;

				// Shapes come from the source meshes, so besides those the only names are ones already typed elsewhere.
				case "MODELDOC_ATTRIBUTE_SUBTYPE_MORPH_SHAPE_NAME":
					foreach ( var value in ValuesOfSubtype( node, subtype ) )
						yield return value;
					break;

				case "MODELDOC_ATTRIBUTE_SUBTYPE_MORPH_CHANNEL_NAME":
					if ( node.ClassName == "MorphControl" )
						yield return node.Name;
					foreach ( var value in ValuesOfSubtype( node, subtype ) )
						yield return value;
					break;

				default:
					if ( MatchesSubtypeDomain( node, subtype ) )
						yield return node.Name;
					break;
			}
		}
	}

	private static IEnumerable<string> ValuesOfSubtype( ModelDocNode node, string subtype )
	{
		if ( node.Schema is null )
			yield break;

		foreach ( var attribute in ModelDocSchemaData.Instance.GetInheritedAttributes( node.Schema.ClassName ) )
		{
			if ( GetSubtype( attribute, attribute.SerializedName ) == subtype &&
				node.TryGetMember( attribute.SerializedName, out var value ) && value is Kv3StringValue text )
			{
				yield return text.Value;
			}
		}
	}

	private static bool IsA( ModelDocNode node, string className ) =>
		node.Schema is not null &&
		ModelDocSchemaData.Instance.GetBaseChain( node.Schema.ClassName ).Any( x => x.ClassName == className );

	private static bool MatchesSubtypeDomain( ModelDocNode node, string subtype )
	{
		return subtype switch
		{
			"MODELDOC_ATTRIBUTE_SUBTYPE_ATTACHMENT_NAME" => node.ClassName == "Attachment",
			"MODELDOC_ATTRIBUTE_SUBTYPE_BODY_GROUP_NAME" => node.ClassName == "BodyGroup",
			"MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME" => node.ClassName == "Bone",
			"MODELDOC_ATTRIBUTE_SUBTYPE_BREAK_PIECE_NAME" => IsA( node, "CModelDocBaseBreakPiece" ),
			"MODELDOC_ATTRIBUTE_SUBTYPE_CONFIG_NAME" => node.ClassName.Contains( "Config", StringComparison.Ordinal ),
			"MODELDOC_ATTRIBUTE_SUBTYPE_MATERIAL_GROUP_NAME" => node.ClassName == "MaterialGroup",
			"MODELDOC_ATTRIBUTE_SUBTYPE_MESH_NODE_NAME" => IsA( node, "CModelDocRenderMeshFile" ) || IsA( node, "CModelDocRenderMesh" ) ||
				IsA( node, "CModelDocRenderPrimitiveMesh" ),
			"MODELDOC_ATTRIBUTE_SUBTYPE_PHYSICS_SHAPE_NAME" => IsA( node, "CModelDocBasePhysicsShape" ),
			_ => false
		};
	}

	private static void AddNonEmpty( HashSet<string> values, string value )
	{
		if ( !string.IsNullOrWhiteSpace( value ) )
			values.Add( value );
	}

	private static bool TryGetRange( ModelDocAttributeSchema attribute, out double minimum, out double maximum )
	{
		minimum = attribute?.Minimum ?? 0;
		maximum = attribute?.Maximum ?? 0;
		return attribute?.Minimum is not null && attribute.Maximum is not null;
	}
}
