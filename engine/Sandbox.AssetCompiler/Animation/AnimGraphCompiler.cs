namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Compiles .vanmgrph, animation graphs from before .ag. The engine plays a single list of nodes, so the ones in groups and
/// subgraphs are put in it, and the ones the graph's result doesn't come from are left out.
/// </summary>
sealed class AnimGraphCompiler : TypeCompiler
{
	public override string Identifier => "CompileAnimgraph";

	public override string Extension => "vanmgrph";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("KV3 Compiler Version", 1)];

	public override void Compile( CompileContext context )
	{
		if ( context.Describing ) return;

		var graph = AnimGraphFormat.Read( context.ReadSourceText(), context.ResourceName );
		var subgraphs = new Dictionary<string, Kv3ObjectValue>( StringComparer.OrdinalIgnoreCase );
		ReadSubgraphs( context, graph.Get( "m_nodeManager" ), subgraphs );
		foreach ( var subgraph in subgraphs.Values )
		{
			AddMissing( graph, "m_pParameterList", "CAnimParameterList", "m_Parameters", subgraph.GetArray( "m_localParameters" ), "m_id" );
			AddMissing( graph, "m_pTagManager", "CAnimTagManager", "m_tags", subgraph.GetArray( "m_localTags" ), "m_tagID" );
		}

		graph.Set( "m_nodeManager", new AnimGraphFlattener( context, subgraphs ).Flatten( graph.Get( "m_nodeManager" ) ) );
		context.WriteData( graph, AnimGraphFormat.Current );
	}

	/// <summary>Reads the subgraphs nodes use, and the ones those use. One that isn't there is left out, and compiled in if it appears.</summary>
	static void ReadSubgraphs( CompileContext context, Kv3Value nodes, Dictionary<string, Kv3ObjectValue> found )
	{
		foreach ( var node in nodes.GetArray( "m_nodes" ).Select( x => x.Get( "value" ) ) )
		{
			switch ( node.GetString( "_class" ) )
			{
				case "CGroupAnimNode":
					ReadSubgraphs( context, node.Get( "m_nodeManager" ), found );
					break;

				case "CSubGraphAnimNode":
					var path = AnimGraphFlattener.SubgraphPath( node );
					if ( path.Length == 0 || found.ContainsKey( path ) ) break;
					if ( context.ReadInputText( path, optional: context.Resolve( path ) is null ) is not { } text )
					{
						context.Warning( $"Can't find {path}, so the graph has nothing where it's used", node.GetString( "m_sName" ) );
						break;
					}
					context.AddReference( path, "vsubgrph" );
					var subgraph = found[path] = AnimGraphFormat.Read( text, path );
					ReadSubgraphs( context, subgraph.Get( "m_nodeManager" ), found );
					break;
			}
		}
	}

	/// <summary>A subgraph has copies of the parameters and tags it uses, for graphs that don't have them yet.</summary>
	static void AddMissing( Kv3ObjectValue graph, string owner, string type, string list, IReadOnlyList<Kv3Value> items, string id )
	{
		if ( items.Count == 0 ) return;
		if ( graph.Get( owner ) is not Kv3ObjectValue manager ) graph.Set( owner, manager = new Kv3ObjectValue { { "_class", type } } );
		if ( manager.Get( list ) is not Kv3ArrayValue all ) manager.Set( list, all = [] );

		var known = all.Values.Select( x => AnimGraphFormat.Id( x.Get( id ) ) ).ToHashSet();
		all.Values.AddRange( items.Where( x => x is Kv3ObjectValue && known.Add( AnimGraphFormat.Id( x.Get( id ) ) ) ) );
	}
}
