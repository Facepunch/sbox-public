using System.Runtime.CompilerServices;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Makes one list of the nodes a graph's result comes from. A node in a group or a subgraph is reached through the group's
/// outputs, and reaches the nodes outside through its inputs. Every use of a subgraph gets its own copy of the nodes.
/// </summary>
sealed class AnimGraphFlattener( CompileContext context, IReadOnlyDictionary<string, Kv3ObjectValue> subgraphs )
{
	/// <summary>Far more than any graph has, but subgraphs that each use the next one twice get here fast.</summary>
	const int MostNodes = 1 << 20;

	readonly SortedDictionary<uint, Kv3ObjectValue> made = [];

	/// <summary>The graph's own nodes, a group's, or one use of a subgraph's.</summary>
	sealed class Level( Kv3Value nodes )
	{
		public Dictionary<uint, Kv3ObjectValue> Nodes { get; } = NodesOf( nodes );

		/// <summary>Where the group or subgraph is used, by which node, and the subgraph's file.</summary>
		public Level Outer { get; init; }
		public Kv3ObjectValue User { get; init; }
		public string File { get; init; }

		public Dictionary<uint, Level> Inner { get; } = [];

		/// <summary>The ids nodes have in the result. None while one's inputs are being made.</summary>
		public Dictionary<uint, uint> Made { get; } = [];

		static Dictionary<uint, Kv3ObjectValue> NodesOf( Kv3Value nodes )
		{
			var found = new Dictionary<uint, Kv3ObjectValue>();
			foreach ( var item in nodes.GetArray( "m_nodes" ) )
			{
				if ( item.Get( "value" ) is Kv3ObjectValue node ) found[AnimGraphFormat.Id( item.Get( "key" ) )] = node;
			}
			return found;
		}
	}

	public static string SubgraphPath( Kv3Value node ) => node.GetString( "m_subGraphFilename" ).Replace( '\\', '/' );

	static string Name( Kv3Value node ) => node.GetString( "m_sName" );

	static string Type( Kv3Value node ) => node.GetString( "_class" );

	public Kv3Value Flatten( Kv3Value nodes )
	{
		var level = new Level( nodes );
		var (id, root) = level.Nodes.FirstOrDefault( x => Type( x.Value ) == "CRootAnimNode" );
		if ( root is null ) throw new CompileException( "The graph has no final pose" );

		Make( level, id, root );
		return new Kv3ObjectValue
		{
			{ "_class", "CAnimNodeManager" },
			{ "m_nodes", Kv3Format.List( made, x => new Kv3ObjectValue { { "key", AnimGraphFormat.Id( x.Key ) }, { "value", x.Value } } ) },
		};
	}

	/// <summary>Copies a node and what it needs to the result, and returns the id it has there.</summary>
	uint Make( Level level, uint id, Kv3ObjectValue node )
	{
		if ( level.Made.TryGetValue( id, out var known ) )
		{
			if ( known == AnimGraphFormat.None ) throw new CompileException( $"The node \"{Name( node )}\" ({id}) gets its input from itself" );
			return known;
		}
		if ( made.Count >= MostNodes ) throw new CompileException( $"The graph has more than {MostNodes} nodes with its subgraphs" );
		if ( !RuntimeHelpers.TryEnsureSufficientExecutionStack() ) throw new CompileException( "The graph has too many nodes in a row" );

		level.Made[id] = AnimGraphFormat.None;
		var copy = (Kv3ObjectValue)node.Clone();
		foreach ( var connection in Connections( copy ) )
		{
			var input = Follow( level, connection, node );
			connection.Set( "m_nodeID", AnimGraphFormat.Id( input ) );
			connection.Set( "m_outputID", AnimGraphFormat.Id( AnimGraphFormat.None ) );
		}

		// Another copy of a subgraph can have taken the id. An odd step gets to every number there is.
		var free = id;
		while ( free == AnimGraphFormat.None || !made.TryAdd( free, copy ) ) free += 0x9e3779b9;
		copy.Set( "m_nNodeID", AnimGraphFormat.Id( free ) );
		return level.Made[id] = free;
	}

	/// <summary>The id in the result of the node a connection leads to, through any groups and subgraphs.</summary>
	uint Follow( Level level, Kv3Value connection, Kv3ObjectValue user )
	{
		for ( var steps = 0; ; steps++ )
		{
			var id = AnimGraphFormat.Id( connection.Get( "m_nodeID" ) );
			var output = AnimGraphFormat.Id( connection.Get( "m_outputID" ) );
			if ( id == AnimGraphFormat.None ) return AnimGraphFormat.None;
			if ( steps > 1000 ) throw new CompileException( $"An input of \"{Name( user )}\" only leads round groups" );
			if ( !level.Nodes.TryGetValue( id, out var node ) )
			{
				context.Warning( $"An input comes from node {id}, which isn't there", Name( user ) );
				return AnimGraphFormat.None;
			}

			switch ( Type( node ) )
			{
				case "CGroupAnimNode" or "CSubGraphAnimNode":
					level = Open( level, id, node );
					if ( level is null ) return AnimGraphFormat.None;
					var results = level.Nodes.Values.LastOrDefault( x => Type( x ) == "CGroupOutputAnimNode" );
					var item = results.GetArray( "m_proxyItems" ).FirstOrDefault( x => AnimGraphFormat.Id( x.Get( "m_outputID" ) ) == output );
					if ( item is null ) context.Warning( $"\"{Name( node )}\" doesn't have the output an input comes from", Name( user ) );
					connection = item.Get( "m_inputConnection" );
					break;

				case "CGroupInputAnimNode":
					connection = level.User.GetArray( "m_inputConnectionMap" ).FirstOrDefault( x => AnimGraphFormat.Id( x.Get( "key" ) ) == output ).Get( "value" );
					level = level.Outer;
					break;

				default:
					return Make( level, id, node );
			}
		}
	}

	/// <summary>What's in a group or subgraph. Null for a subgraph that's missing.</summary>
	Level Open( Level level, uint id, Kv3ObjectValue node )
	{
		if ( level.Inner.TryGetValue( id, out var inner ) ) return inner;
		if ( Type( node ) == "CGroupAnimNode" )
		{
			inner = new( node.Get( "m_nodeManager" ) ) { Outer = level, User = node };
		}
		else
		{
			var path = SubgraphPath( node );
			for ( var outer = level; outer is not null; outer = outer.Outer )
			{
				if ( path.Equals( outer.File, StringComparison.OrdinalIgnoreCase ) ) throw new CompileException( $"{path} uses itself" );
			}
			if ( subgraphs.TryGetValue( path, out var subgraph ) ) inner = new( subgraph.Get( "m_nodeManager" ) ) { Outer = level, User = node, File = path };
		}
		return level.Inner[id] = inner;
	}

	/// <summary>A node's inputs, which are in its lists of children and states for some.</summary>
	static IEnumerable<Kv3ObjectValue> Connections( Kv3Value value ) => value switch
	{
		Kv3ObjectValue data when data.Has( "m_nodeID" ) => [data],
		Kv3ObjectValue data => data.Members.SelectMany( x => Connections( x.Value ) ),
		Kv3ArrayValue array => array.Values.SelectMany( Connections ),
		_ => [],
	};
}
