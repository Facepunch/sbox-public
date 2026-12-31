namespace Editor.AnimGraph.Nodes;

/// <summary>Passes the input through unchanged. Drag to route a wire or add a comment to label it.</summary>
[Hide, Title( "Reroute" ), Icon( "route" )]
public sealed class RerouteNode : Node
{
	[Property] public string Comment { get; set; }

	[Input, Hide, Title( "" )]
	public NodeInput Input { get; set; }

	[Output, Hide, Title( "" ), JsonIgnore]
	public object Result => default;

	[JsonIgnore]
	internal AnimPlugOut SourceOutput
	{
		get
		{
			if ( Graph is not Data graph )
				return null;

			var input = Input;
			for ( var remaining = graph.Nodes.Count(); remaining > 0 && input.IsValid; remaining-- )
			{
				if ( graph.FindNode( input.Identifier ) is not RerouteNode reroute )
					return GetConnectedOutput( input );

				if ( input.Output != nameof( Result ) )
					return null;

				input = reroute.Input;
			}

			return null;
		}
	}

	public override GraphValueKind OutputKind => SourceOutput?.Node.OutputKind ?? GraphValueKind.Unknown;


	internal override GraphBuilder.Node Compile( Compiler compiler )
	{
		if ( GetConnectedOutput( Input )?.Node is not Node source )
		{
			compiler.Error( "Reroute has no input connected", this );
			return compiler.ReferencePose();
		}

		return compiler.Emit( source );
	}
}
