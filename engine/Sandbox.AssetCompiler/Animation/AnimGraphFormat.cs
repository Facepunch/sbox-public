namespace Sandbox.AssetCompiler.Animation;

/// <summary>Reads .vanmgrph and .vsubgrph files, bringing ones saved by older versions of the editor up to date.</summary>
static class AnimGraphFormat
{
	/// <summary>The id of no node, output or parameter.</summary>
	public const uint None = uint.MaxValue;

	/// <summary>The engine only loads this one.</summary>
	public static readonly Guid Current = new( "0f7898b8-5471-45c4-9867-cd9c46bcfdb5" );

	static readonly Guid[] versions = [Kv3Format.Generic, new( "f8b33802-7e19-4164-9dd5-2d3c9a193c22" ), new( "ed501b4a-4c4b-4832-917c-534fe2787259" ), Current];

	public static Kv3ObjectValue Read( string text, string path )
	{
		Kv3Document document;
		try
		{
			document = Kv3TextSerializer.Parse( text );
		}
		catch ( Kv3ParseException exception )
		{
			throw new CompileException( $"Can't read {path}: {exception.Message}", exception );
		}

		var version = Guid.TryParse( document.Header.FormatVersion, out var format ) ? Array.IndexOf( versions, format ) : -1;
		if ( version < 0 || document.Root is not Kv3ObjectValue graph ) throw new CompileException( $"{path} isn't an animation graph" );

		if ( version < 1 ) AddChainSettings( graph );
		if ( version < 2 ) AddMovementManager( graph );
		if ( version < 3 ) AddNodeManager( graph );
		return graph;
	}

	public static uint Id( Kv3Value value ) => (uint)value.Get( "m_id" ).AsInteger( None );

	public static Kv3Value Id( uint id ) => new Kv3ObjectValue { { "m_id", id } };

	public static Kv3Value Connection( uint node ) => new Kv3ObjectValue { { "m_nodeID", Id( node ) }, { "m_outputID", Id( None ) } };

	/// <summary>Sets a member, adding it if it isn't there.</summary>
	public static void Set( this Kv3ObjectValue data, string name, Kv3Value value )
	{
		if ( data.Find( name ) is { } member ) member.Value = value;
		else data.Add( name, value );
	}

	/// <summary>Chains to solve were only names.</summary>
	static void AddChainSettings( Kv3ObjectValue graph )
	{
		foreach ( var node in Objects( graph ).Where( x => x.GetString( "_class" ) == "CSolveIKChainAnimNode" ) )
		{
			if ( node.Get( "m_IkChains" ) is not Kv3ArrayValue chains ) continue;
			for ( var i = 0; i < chains.Values.Count; i++ )
			{
				if ( chains.Values[i].Untyped() is not Kv3StringValue name ) continue;
				chains.Values[i] = new Kv3ObjectValue { { "m_IkChain", name.Value }, { "m_SolverSettingSource", "Default" }, { "m_TargetSettingSource", "Default" } };
			}
		}
	}

	/// <summary>Motors were in the graph itself.</summary>
	static void AddMovementManager( Kv3ObjectValue graph )
	{
		if ( graph.Has( "m_pMovementManager" ) ) return;
		if ( Objects( graph ).LastOrDefault( x => x.GetString( "_class" ) == "CAnimMotorList" ) is not { } motors ) return;
		graph.Members.RemoveAll( x => x.Value == motors );
		graph.Set( "m_pMovementManager", new Kv3ObjectValue { { "_class", "CAnimMovementManager" }, { "m_MotorList", motors } } );
	}

	/// <summary>So were nodes, whose inputs were only the ids of other nodes.</summary>
	static void AddNodeManager( Kv3ObjectValue graph )
	{
		if ( graph.Find( "m_nodes" ) is { } nodes )
		{
			graph.Members.Remove( nodes );
			graph.Set( "m_nodeManager", new Kv3ObjectValue { { "_class", "CAnimNodeManager" }, { "m_nodes", nodes.Value } } );
		}

		foreach ( var node in Objects( graph ) )
		{
			switch ( node.GetString( "_class" ) )
			{
				case "CAddAnimNode":
					Connect( node, "m_baseChildID", "m_baseInput" );
					Connect( node, "m_additiveChildID", "m_additiveInput" );
					break;
				case "CSubtractAnimNode":
					Connect( node, "m_baseChildID", "m_baseInputConnection" );
					Connect( node, "m_subtractChildID", "m_subtractInputConnection" );
					break;
				case "CBoneMaskAnimNode":
					Connect( node, "m_child1ID", "m_inputConnection1" );
					Connect( node, "m_child2ID", "m_inputConnection2" );
					break;
				case "CBlendAnimNode" or "CChoiceAnimNode":
					foreach ( var child in node.GetArray( "m_children" ).OfType<Kv3ObjectValue>() ) Connect( child, "m_nodeID", "m_inputConnection" );
					break;
				case "CStateMachineAnimNode":
					foreach ( var state in node.GetArray( "m_states" ).OfType<Kv3ObjectValue>() ) Connect( state, "m_childNodeID", "m_inputConnection" );
					break;
				case "CSelectorAnimNode" when node.Get( "m_children" ) is Kv3ArrayValue children:
					for ( var i = 0; i < children.Values.Count; i++ )
					{
						if ( children.Values[i].Has( "m_id" ) ) children.Values[i] = Connection( Id( children.Values[i] ) );
					}
					break;
				default:
					Connect( node, "m_childID", "m_inputConnection" );
					break;
			}
		}
	}

	static void Connect( Kv3ObjectValue data, string old, string name )
	{
		if ( data.Find( old ) is not { } member ) return;
		data.Members.Remove( member );
		data.Set( name, Connection( Id( member.Value ) ) );
	}

	/// <summary>Every object in the data, as it is before any are changed.</summary>
	static List<Kv3ObjectValue> Objects( Kv3Value value )
	{
		var found = new List<Kv3ObjectValue>();
		var left = new Stack<Kv3Value>( [value] );
		while ( left.TryPop( out var next ) )
		{
			switch ( next.Untyped() )
			{
				case Kv3ObjectValue data:
					found.Add( data );
					foreach ( var member in data.Members ) left.Push( member.Value );
					break;
				case Kv3ArrayValue array:
					foreach ( var item in array.Values ) left.Push( item );
					break;
			}
		}
		return found;
	}
}
