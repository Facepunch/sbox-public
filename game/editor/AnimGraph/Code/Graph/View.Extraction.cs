namespace Editor.AnimGraph;

public sealed partial class View
{
	private sealed record ExtractionPlan(
		Node[] NodesToRemove,
		Node[] NodesToCopy,
		AnimPlugOut Output,
		AnimPlugIn[] Consumers,
		Vector2 ReplacementPosition );

	private async void ExtractSelection( ExtractionPlan plan )
	{
		var graph = Graph;
		var snapshot = graph.Serialize( indented: false );
		var host = PanelWindow.FromPanel( this );
		var file = await host.PickSaveFile( System.IO.Path.Combine( Project.Current.GetAssetsPath(), "subgraph.ag" ), "Animation graph|ag" );
		if ( !IsValid || string.IsNullOrEmpty( file ) || graph != Graph || graph.Serialize( indented: false ) != snapshot )
			return;
		if ( !System.IO.Path.HasExtension( file ) ) file += ".ag";
		if ( _window.IsOpenGraph( file ) )
		{
			Log.Warning( "Choose a different destination or close the open graph first." );
			return;
		}

		var childGraph = CreateExtractedGraph( plan );
		var session = Session.Create( childGraph );
		var result = session.Save( file );

		foreach ( var warning in result.Warnings )
		{
			if ( warning.IsError )
				Log.Error( $"AnimGraph: {warning}" );
			else
				Log.Warning( $"AnimGraph: {warning}" );
		}

		var asset = session.Asset;

		var referenceNode = new InternalReferencedGraphNode
		{
			GraphPath = asset.Path,
			Position = SnapPosition( plan.ReplacementPosition )
		};

		ReplaceSelection( plan, referenceNode );
		_window.CommitChange( "Extract AnimGraph" );
	}

	private void ReplaceSelection( ExtractionPlan plan, Node replacement )
	{
		foreach ( var node in plan.NodesToRemove )
			Graph.RemoveNode( node );

		Graph.AddNode( replacement );
		var replacementOutput = replacement.Outputs.Single();

		foreach ( var consumer in plan.Consumers )
			consumer.ConnectedOutput = replacementOutput;

		RebuildFromGraph();
		SelectNode( replacement );
	}

	private Data CreateExtractedGraph( ExtractionPlan plan )
	{
		var childGraph = new Data();
		childGraph.Deserialize( Graph.SerializeNodes( plan.NodesToCopy ) );
		childGraph.TargetModel = Graph.Root.TargetModel;
		childGraph.TargetSkeleton = Graph.Root.TargetSkeleton;
		childGraph.PreviewFocusBone = Graph.Root.PreviewFocusBone;

		var parameterNames = plan.NodesToCopy
			.OfType<ParameterNode>()
			.Select( x => x.ParameterName )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

		childGraph.Parameters.Clear();
		foreach ( var parameter in Graph.Root.Parameters.Where( x => parameterNames.Contains( x.Name ) ) )
			childGraph.Parameters.Add( new Parameter().CopyFrom( parameter ) );

		var outputNode = childGraph.FindNode( plan.Output.Node.Identifier );
		var result = new PoseResultNode
		{
			Position = outputNode.Position + new Vector2( 320, 0 ),
			Pose = new NodeInput
			{
				Identifier = outputNode.Identifier,
				Output = plan.Output.Identifier
			}
		};

		childGraph.AddNode( result );
		return childGraph;
	}

	private bool TryCreateExtractionPlan( out ExtractionPlan plan, out string reason )
	{
		plan = null;
		reason = null;

		if ( Graph is not { Kind: GraphKind.BlendTree } )
		{
			reason = "Only pose graphs can be extracted as reusable AnimGraphs.";
			return false;
		}

		var selectedUis = Selection.Cast<Card>().ToArray();
		var selected = selectedUis.Select( x => x.Node ).ToHashSet();
		var nodesToRemove = selected.Where( x => x is not PoseResultNode ).ToArray();
		if ( nodesToRemove.Length == 0 || nodesToRemove.Any( x => !x.CanRemove ) )
		{
			reason = "Select one or more removable pose nodes.";
			return false;
		}

		var removeSet = nodesToRemove.ToHashSet();
		var nodesToCopy = removeSet.ToHashSet();

		foreach ( var node in nodesToRemove )
		{
			foreach ( var input in node.Inputs )
			{
				if ( input.ConnectedOutput?.Node is not Node source || removeSet.Contains( source ) )
					continue;

				if ( source is not ParameterNode )
				{
					reason = $"'{node.DisplayInfo.Name}' depends on an unselected node. Select it before extracting.";
					return false;
				}

				nodesToCopy.Add( source );
			}
		}

		foreach ( var parameter in nodesToCopy.OfType<ParameterNode>() )
		{
			if ( Graph.Root.VirtualParameters.Any( x => string.Equals( x.Name, parameter.ParameterName, StringComparison.OrdinalIgnoreCase ) ) )
			{
				reason = "Virtual parameters cannot be extracted into a reusable graph.";
				return false;
			}

			if ( !Graph.Root.Parameters.Any( x => string.Equals( x.Name, parameter.ParameterName, StringComparison.OrdinalIgnoreCase ) ) )
			{
				reason = $"Parameter '{parameter.ParameterName}' is not defined on the graph.";
				return false;
			}
		}

		var outgoing = Graph.Nodes
			.OfType<Node>()
			.Where( x => !removeSet.Contains( x ) )
			.SelectMany( x => x.Inputs )
			.Where( x => x.ConnectedOutput?.Node is Node source && removeSet.Contains( source ) )
			.ToArray();

		var outputs = outgoing
			.Select( x => x.ConnectedOutput )
			.Distinct()
			.ToArray();

		if ( outputs.Length == 0 )
		{
			var internalInputs = removeSet.SelectMany( x => x.Inputs ).Select( x => x.ConnectedOutput ).ToHashSet();
			outputs = removeSet
				.SelectMany( x => x.Outputs )
				.Where( x => x.Type == typeof( PoseLink ) && !internalInputs.Contains( x ) )
				.ToArray();
		}

		if ( outputs.Length != 1 )
		{
			reason = "The selection must have exactly one pose output.";
			return false;
		}

		var output = outputs[0];
		if ( output.Type != typeof( PoseLink ) || outgoing.Any( x => x.ConnectedOutput != output ) )
		{
			reason = "Only one pose output may leave the extracted selection.";
			return false;
		}

		var removableUis = selectedUis.Where( x => removeSet.Contains( x.Node ) ).ToArray();
		var min = removableUis.Select( x => x.Bounds.TopLeft ).Aggregate( (a, b) => a.ComponentMin( b ) );
		var max = removableUis.Select( x => x.Bounds.BottomRight ).Aggregate( (a, b) => a.ComponentMax( b ) );

		plan = new ExtractionPlan( nodesToRemove, [.. nodesToCopy], output, outgoing, (min + max) * 0.5f );
		return true;
	}

	/// <summary>
	/// A parameter node fresh from the palette references nothing - bind it to
	/// the first parameter of its type, or define a new one, so the node and
	/// the parameters dock always agree.
	/// </summary>
	private void OnNodeCreated( Node node )
	{
		if ( node is not Nodes.ParameterNode parameterNode || !string.IsNullOrWhiteSpace( parameterNode.ParameterName ) )
			return;

		var root = _window.Graph;
		var parameter = root.Parameters.FirstOrDefault( p => p.Type == parameterNode.ParameterType );

		if ( parameter is null )
		{
			parameter = new Parameter
			{
				Name = root.UniqueParameterName( parameterNode.ParameterType.ToString() ),
				Type = parameterNode.ParameterType
			};
			root.Parameters.Add( parameter );
		}

		parameterNode.ParameterName = parameter.Name;
	}
}
