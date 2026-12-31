using Sandbox.Helpers;

namespace Editor.AnimGraph;

internal enum GraphChangeScope
{
	Runtime,
	EditorOnly
}

public partial class Window
{
	private string _savedState;
	private string _selectedParameterName;
	private UndoSystem _undoSystem;
	private string _pendingUndoName;
	private GraphChangeScope _pendingChangeScope = GraphChangeScope.Runtime;
	private string _committedState;
	private StateMachineNode _selectedStateMachine;
	private StateMachineNode.State _selectedState;
	private string _selectedStateName;
	private object _primarySelectionContext;
	private object _primarySelectionItem;

	internal void PushGraphUndo( string name, GraphChangeScope changeScope = GraphChangeScope.Runtime )
	{
		_pendingUndoName = name;
		_pendingChangeScope = changeScope;
	}

	internal void PushGraphRedo() => CommitChange( _pendingUndoName, _pendingChangeScope );

	internal void CommitChange( string name, GraphChangeScope changeScope = GraphChangeScope.Runtime )
	{
		_pendingUndoName = null;
		_pendingChangeScope = GraphChangeScope.Runtime;

		_session.Normalize();
		var pre = _committedState;
		var post = _graph.Serialize( indented: false );

		if ( pre is null || pre == post )
		{
			_committedState = post;
			return;
		}

		_committedState = post;
		_undoSystem.Insert( name ?? "Edit Graph", () => RestoreGraphState( pre, changeScope ), () => RestoreGraphState( post, changeScope ) );
		OnCommitted( changeScope );

		if ( changeScope == GraphChangeScope.Runtime )
			NotifyGraphEdited();
	}

	/// <summary>
	/// Tell docks the graph changed so they can refresh, instead of them polling every frame.
	/// </summary>
	private void NotifyGraphEdited()
	{
		_parameterReferences = null;
		_parameterList?.OnGraphEdited();
		_clipList?.OnGraphEdited();
		_variationEditor?.OnGraphEdited();
		_editor.UpdateToolbar( this );
		(_pageCanvas as INodePage)?.OnGraphEdited();
	}

	private void RestoreGraphState( string state, GraphChangeScope changeScope )
	{
		var graph = new Data();
		graph.Deserialize( state );

		// The variation being edited isn't part of the serialized state, so it'd reset to the
		// default one on every undo - it falls back to default if the variation is gone
		graph.SelectedVariationID = _graph?.SelectedVariationID;

		var previous = (_graph?.Parameters ?? []).DistinctBy( p => p.Name ).ToDictionary( p => p.Name );
		for ( var i = 0; i < graph.Parameters.Count; i++ )
		{
			if ( previous.TryGetValue( graph.Parameters[i].Name, out var existing ) )
				graph.Parameters[i] = existing.CopyFrom( graph.Parameters[i] );
		}

		var previousVirtual = (_graph?.VirtualParameters ?? []).DistinctBy( p => p.Name ).ToDictionary( p => p.Name );
		for ( var i = 0; i < graph.VirtualParameters.Count; i++ )
		{
			if ( previousVirtual.TryGetValue( graph.VirtualParameters[i].Name, out var existing )
				&& existing.GetType() == graph.VirtualParameters[i].GetType() )
				graph.VirtualParameters[i] = existing.CopyFrom( graph.VirtualParameters[i] );
		}

		_session.ReplaceGraph( graph );
		_clipList?.SetGraph( graph );
		_committedState = state;
		_clipInfo = null;
		NotifyGraphEdited();

		_preview?.RebuildModel();

		var stale = _nav.FindIndex( page => ResolvePage( page ) is null );
		if ( stale > 0 )
			_nav.RemoveRange( stale, _nav.Count - stale );

		ShowPage();
		OnCommitted( changeScope );
	}

	internal void ClearHistory()
	{
		_undoSystem.Initialize();
		_editor.UpdateToolbar( this );
	}

	internal bool Undo() => _undoSystem.Undo();

	internal bool Redo() => _undoSystem.Redo();

	private void CutSelection()
	{
		if ( FocusedNodePage?.CutSelection() == true )
			return;

		FocusedGraphView?.CutSelection();
	}

	private void CopySelection()
	{
		if ( FocusedNodePage?.CopySelection() == true )
			return;

		FocusedGraphView?.CopySelection();
	}

	private void PasteSelection()
	{
		if ( FocusedNodePage?.PasteSelection() == true )
			return;

		FocusedGraphView?.PasteSelection();
	}

	private void DuplicateSelection() => FocusedGraphView?.DuplicateSelection();

	private void SelectAll() => FocusedGraphView?.SelectAll();

	private void ClearSelection() => FocusedGraphView?.ClearSelection();

	private void CenterOnSelection() => FocusedGraphView?.CenterOnSelection();

	private INodePage FocusedNodePage => (_workspace?.SecondaryView.HasFocus ?? false) ? null : _pageCanvas as INodePage;

	private View FocusedGraphView => (_workspace?.SecondaryView.HasFocus ?? false) ? _workspace.SecondaryView
		: (_pageCanvas as INodePage)?.FocusedGraphView
		?? (_graphView.HasFocus || _graphView.Style.Display == Sandbox.UI.DisplayMode.Flex ? _graphView : null);

	private void OnCommitted( GraphChangeScope changeScope )
	{
		Dirty = _session.HasRepairs || _committedState != _savedState;
		UpdateTitle();

		if ( changeScope == GraphChangeScope.EditorOnly )
			return;

		_previewCompileStale = true;

		if ( _autoCompilePreviewEnabled && !Saving )
			CompilePreview( _committedState );
	}

	private void UpdateTitle() => TitleChanged?.Invoke();

	public void OnNodeSelected( View source, Node node )
	{
		if ( node is null && _clipInfo is not null )
			return;

		_clipInfo = null;

		if ( source != _workspace?.SecondaryView )
		{
			_primarySelectionContext = node;
			_primarySelectionItem = node;
			_selectedState = null;
			_selectedStateMachine = null;
			_workspace?.Show( node, node );
		}

		ApplyNodeSelection( node );
	}

	internal void OnCanvasSelection( object context, object item )
	{
		_clipInfo = null;
		_primarySelectionContext = context;
		_primarySelectionItem = item;
		_selectedStateMachine = context as StateMachineNode;
		_selectedState = item as StateMachineNode.State;
		_selectedStateName = _selectedState?.Name;
		_workspace?.Show( context, item );

		if ( _properties is not null )
			_properties.Target = item ?? context ?? (object)_graph;
	}

	internal SecondaryGraphInfo? ResolveSecondaryGraph( object context, object selected )
	{
		if ( selected is ParameterNode parameter && FindVirtualParameter( parameter ) is { } virtualParameter )
			return new( virtualParameter.Graph, virtualParameter.Name, "Virtual Parameter", "vibration", GraphColors.Yellow, $"parameter:{virtualParameter.Identifier}" );

		if ( selected is Node node && node.SecondaryGraph is { } graph )
		{
			var (title, icon) = SubGraphInfo( node, graph );
			return new( graph, node.DisplayInfo.Name, title, icon, node.PrimaryColor, $"node:{node.Identifier}" );
		}

		if ( context is Nodes.Blend2DNode blend && selected is Nodes.Blend2DNode.BlendPoint point )
		{
			var index = blend.Points.IndexOf( point );
			return new( point.Graph, blend.PointTitle( index ), "Blend Point", "grain", blend.PrimaryColor, $"{blend.Identifier}:point:{index}" );
		}

		if ( context is Nodes.Blend1DNode blend1D && selected is Nodes.Blend1DNode.BlendPoint point1D )
		{
			var index = blend1D.Points.IndexOf( point1D );
			return new( point1D.Graph, blend1D.PointTitle( index ), "Blend Point", "linear_scale", blend1D.PrimaryColor, $"{blend1D.Identifier}:point:{index}" );
		}

		if ( context is not StateMachineNode machine )
			return null;

		return selected switch
		{
			StateMachineNode.State state => new( state.LayerGraph, state.Name, "State Layer Data", "layers", GraphColors.Red, $"{machine.Identifier}:state:{state.Name}" ),
			StateMachineNode.Conduit conduit => new( conduit.Graph, $"{conduit.From} → {conduit.To}", "Transition", "route", GraphColors.Pink, $"{machine.Identifier}:transition:{conduit.From}:{conduit.To}" ),
			StateMachineCanvas.SharedSelection shared => new( shared.GetGraph( machine ), shared.Title, "State Machine", shared.Icon, GraphColors.Pink, $"{machine.Identifier}:{shared.Key}" ),
			_ => null
		};
	}

	internal void RestorePrimarySelection()
	{
		if ( ReferenceEquals( _primarySelectionContext, _primarySelectionItem )
			&& _primarySelectionItem is Node node )
		{
			ApplyNodeSelection( node );
			return;
		}

		_selectedStateMachine = _primarySelectionContext as StateMachineNode;
		_selectedState = _primarySelectionItem as StateMachineNode.State;
		_selectedStateName = _selectedState?.Name;
		_properties.Target = _primarySelectionItem ?? _primarySelectionContext ?? (object)_graph;
	}

	internal void OnTransitionsPasted( StateMachineNode.Conduit conduit, Node[] nodes )
	{
		if ( _workspace?.SecondaryView is { } view && view.Graph == conduit.Graph )
			view.RebuildFromGraph();

		if ( _properties?.Target == conduit )
			_properties.Refresh();
	}

	internal void SelectTransition( TransitionNode transition )
	{
		if ( StateMachineCanvas is { } canvas )
		{
			var machine = canvas.Node;
			object selection = machine.Conduits.FirstOrDefault( conduit => conduit.Graph == transition.Graph );
			if ( selection is null && machine.GlobalGraph == transition.Graph )
				selection = StateMachineCanvas.SharedSelection.GlobalTransitions;

			if ( selection is not null )
			{
				canvas.Select( selection );
				_workspace.FocusSecondaryNode( transition );
				return;
			}
		}

		NavigateToNode( transition.Identifier );
	}

	private void ApplyNodeSelection( Node node )
	{
		_selectedState = null;
		_selectedStateMachine = null;

		if ( node is AnimationClipNode clipNode && !string.IsNullOrWhiteSpace( clipNode.AnimationName ) )
			_properties.PlayAnimation( clipNode.AnimationName );
		else if ( node is AnimationPoseNode poseNode && !string.IsNullOrWhiteSpace( poseNode.AnimationName ) )
			_properties.ShowPose( poseNode );

		_properties.Target = node ?? (object)_graph;
	}

	public void OnClipSelected( string animName )
	{
		_properties.PlayAnimation( animName );

		if ( _clipInfo is null || _clipInfo.AnimationName != animName )
		{
			// The info reads from the clip resource, so a different clip needs a new one
			_clipInfo = new AnimationClipInfo( animName );
		}
		else
		{
			_properties.UpdateClipInfo();
		}

		_properties.Target = _clipInfo;
	}

	public void OnParameterSelected( IParameter parameter )
	{
		_clipInfo = null;
		_selectedParameterName = parameter.Name;
		_properties.Target = parameter;
	}

	internal bool IsSelected( object target ) => _properties?.Target == target;

	internal void ApplyPreviewParameters()
	{
		foreach ( var parameter in _graph?.Parameters ?? [] )
			SetPreviewParameter( parameter );
	}

	internal void SetPreviewParameter( Parameter parameter )
	{
		var renderer = _preview?.ModelRenderer;
		if ( renderer is null || string.IsNullOrWhiteSpace( parameter.Name ) )
			return;

		var parameters = renderer.Animation.Parameters;
		switch ( parameter.Type )
		{
			case AnimParameterType.Float: parameters.Set( parameter.Name, parameter.PreviewFloat, persist: true ); break;
			case AnimParameterType.Bool: parameters.Set( parameter.Name, parameter.PreviewBool, persist: true ); break;
			case AnimParameterType.ID: parameters.Set( parameter.Name, parameter.PreviewID ?? "", persist: true ); break;
			case AnimParameterType.Vector: parameters.Set( parameter.Name, parameter.PreviewVector, persist: true ); break;
			case AnimParameterType.Target:
				if ( !parameter.PreviewTargetIsSet
					|| (parameter.PreviewTargetIsBone && string.IsNullOrWhiteSpace( parameter.PreviewBone )) )
					parameters.UnsetTarget( parameter.Name, persist: true );
				else if ( parameter.PreviewTargetIsBone )
					parameters.SetTargetBone( parameter.Name, parameter.PreviewBone, persist: true );
				else
					parameters.Set( parameter.Name, new Transform( parameter.PreviewPosition, parameter.PreviewRotation ), persist: true );
				break;
		}
	}

	internal bool StartNodeRename( Node node )
	{
		_properties.Target = node;
		_editor.ShowDock( "Properties" );
		return _properties.StartRename();
	}

	internal GraphChangeScope GetPropertyChangeScope( SerializedProperty property ) => _properties.Target switch
	{
		CommentNode => GraphChangeScope.EditorOnly,
		RerouteNode when property?.Name == nameof( RerouteNode.Comment ) => GraphChangeScope.EditorOnly,
		Node when property?.Name == nameof( Node.Title ) => GraphChangeScope.EditorOnly,
		Data when property?.Name is nameof( Data.PreviewBodyGroups ) or nameof( Data.PreviewMaterialGroup )
			or nameof( Data.PreviewAttachments ) || property?.Parent?.Targets.FirstOrDefault() is PreviewAttachment => GraphChangeScope.EditorOnly,
		_ => GraphChangeScope.Runtime
	};

	private void OnPropertyUpdated( SerializedProperty property )
	{
		_parameterReferences = null;
		var target = _properties.Target;

		if ( target is IParameter parameter )
		{
			var oldName = _selectedParameterName ?? parameter.Name;
			if ( oldName != parameter.Name || parameter is Parameter && ParameterList.AffectsIDSelectors( property ) )
			{
				_graph.UpdateParameterReferences( parameter, oldName,
					ParameterList.ResetsIDSelectorOptions( property ) );
			}

			if ( _selectedParameterName is not null && _selectedParameterName != parameter.Name )
			{
				_selectedParameterName = parameter.Name;

				if ( parameter is VirtualParameter virtualParameter )
					OnVirtualParameterRenamed( virtualParameter );
			}

			if ( parameter is Parameter control )
			{
				SetPreviewParameter( control );
			}

			_parameterList?.OnGraphEdited();
		}

		if ( target is StateMachineNode.State state && state == _selectedState
			&& _selectedStateMachine is { } machine && _selectedStateName != state.Name )
		{
			machine.RenameState( _selectedStateName, state );
			_selectedStateName = state.Name;
		}

		var editedNode = target as Node ?? (target == _primarySelectionItem ? _primarySelectionContext as Node : null);
		if ( editedNode is CommentNode { Shrink: false } comment && property?.Name == nameof( CommentNode.Shrink ) )
		{
			var view = _workspace?.SecondaryView is { } secondary && secondary.Graph == comment.Graph ? secondary : FocusedGraphView;
			view?.FreezeComment( comment );
		}
		editedNode?.Update();

		if ( editedNode?.SecondaryGraph is { } secondaryGraph )
		{
			foreach ( var node in secondaryGraph.Nodes.OfType<Node>() )
				node.Update();
		}

		if ( editedNode is IParameterReference )
			_parameterList?.OnGraphEdited();

		var clipsChanged = target switch
		{
			AnimationClipNode or AnimationPoseNode => property?.Name is null or nameof( AnimationClipNode.AnimationName ) or VariationDataNode.SelectedDataProperty,
			Data => property?.Name is null or nameof( Data.TargetModelPath ) or nameof( Data.TargetSkeleton ),
			_ => false
		};

		if ( clipsChanged )
			_clipList?.OnGraphEdited();

		_variationEditor?.OnNodeEdited( editedNode );
		(_pageCanvas as INodePage)?.OnGraphEdited();

		if ( GetPropertyChangeScope( property ) == GraphChangeScope.EditorOnly )
			RebuildBreadcrumb();
	}
}
