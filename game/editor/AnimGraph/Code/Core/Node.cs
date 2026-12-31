using Sandbox.Animation;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Editor.AnimGraph;

internal interface IReorderableInputNode
{
	bool CanReorderInput( AnimPlugIn input );
	void ReorderInput( AnimPlugIn input, AnimPlugIn target );
}

/// <summary>
/// Base class for all AnimGraph nodes. Uses [Input]/[Output] attributes
/// on properties for automatic plug discovery via reflection.
/// </summary>
public abstract class Node
{
	private Vector2 _expandSize;

	[Hide, Browsable( false )]
	public string Identifier { get; set; }

	[Hide, Browsable( false )]
	public Vector2 Position { get; set; }

	public event Action Changed;

	[Hide, Browsable( false )]
	public virtual string Title { get; set; } = "";

	[JsonIgnore, Hide, Browsable( false )]
	public virtual DisplayInfo DisplayInfo
	{
		get
		{
			var info = DefaultDisplayInfo;
			if ( !string.IsNullOrWhiteSpace( Title ) )
				info.Name = Title;
			return info;
		}
	}

	protected virtual DisplayInfo DefaultDisplayInfo => _displayInfo;

	private DisplayInfo _displayInfo;

	internal DisplayInfo TypeDisplayInfo => _displayInfo;

	[JsonIgnore, Hide, Browsable( false )]
	public Data Graph { get; set; }

	/// <summary>
	/// The root graph that owns the model and parameters.
	/// </summary>
	[JsonIgnore, Hide, Browsable( false )]
	public Data Root => Graph?.Root;

	[JsonIgnore, Hide, Browsable( false )]
	public IEnumerable<AnimPlugIn> Inputs => _propertyInputs.Concat( DynamicInputs );

	[JsonIgnore, Hide, Browsable( false )]
	public IEnumerable<AnimPlugOut> Outputs => _propertyOutputs.Concat( DynamicOutputs );

	/// <summary>
	/// Extra inputs beyond the reflected [Input] properties, for nodes with a
	/// variable number of connections (e.g. blend space points).
	/// </summary>
	[JsonIgnore, Hide, Browsable( false )]
	protected virtual IEnumerable<AnimPlugIn> DynamicInputs => [];

	/// <summary>
	/// Extra outputs beyond the reflected [Output] properties, for nodes with a
	/// variable number of outputs (e.g. groups).
	/// </summary>
	[JsonIgnore, Hide, Browsable( false )]
	protected virtual IEnumerable<AnimPlugOut> DynamicOutputs => [];

	/// <summary>
	/// Nested graphs owned by this node (e.g. state machine states and conditions).
	/// </summary>
	[JsonIgnore, Hide, Browsable( false )]
	public virtual IEnumerable<Data> SubGraphs => [];

	[JsonIgnore, Hide, Browsable( false )]
	public virtual Data SecondaryGraph => null;

	/// <summary>
	/// The source node connected to an input, following reroutes, or null.
	/// </summary>
	public Node GetConnectedNode( NodeInput input )
	{
		var graph = Graph;
		var node = input.IsValid ? graph?.FindNode( input.Identifier ) : null;
		return node is RerouteNode reroute ? reroute.SourceOutput?.Node : node;
	}

	public AnimPlugOut GetConnectedOutput( NodeInput input )
	{
		if ( !input.IsValid || Graph is not Data graph )
			return null;

		return graph.FindNode( input.Identifier )?.Outputs.FirstOrDefault( output => output.Identifier == input.Output );
	}

	private List<AnimPlugIn> _propertyInputs;
	private List<AnimPlugOut> _propertyOutputs;
	private GraphValueKind _outputKind;

	[JsonIgnore, Hide, Browsable( false )]
	public virtual bool CanClone => true;

	[JsonIgnore, Hide, Browsable( false )]
	public virtual bool CanRemove => true;

	/// <summary>
	/// True when the graph holds another node of the same type. Lets graph-managed
	/// singletons that normally can't be removed delete stray duplicates.
	/// </summary>
	protected bool HasDuplicate => Graph is { } graph && graph.Nodes.Count( node => node.GetType() == GetType() ) > 1;

	[JsonIgnore, Hide, Browsable( false )]
	public Vector2 ExpandSize
	{
		get => _expandSize;
		set => _expandSize = value;
	}

	[JsonIgnore, Hide, Browsable( false )]
	public virtual Color PrimaryColor { get; } = Color.Lerp( new Color( 0.7f, 0.7f, 0.7f ), GraphColors.Blue, 0.1f );

	[JsonIgnore, Hide, Browsable( false )]
	public bool HasLiveDebugInfo { get; private set; }

	[JsonIgnore, Hide, Browsable( false )]
	public GraphDebug.NodeInfo LiveDebugInfo { get; private set; }

	[JsonIgnore, Hide, Browsable( false )]
	public bool HasInvalidLiveHighlightOverride { get; private set; }

	[JsonIgnore, Hide, Browsable( false )]
	public bool IsLive => HasLiveDebugInfo && LiveDebugInfo.IsActive;

	[JsonIgnore, Hide, Browsable( false )]
	public virtual GraphValueKind OutputKind => _outputKind;

	[JsonIgnore, Hide, Browsable( false )]
	public bool HasPoseOutput => OutputKind == GraphValueKind.Pose;

	[JsonIgnore, Hide, Browsable( false )]
	public bool HasValueOutput => ValueDebug.IsSupported( OutputKind );

	/// <summary>
	/// True when this node has anything to show in the Properties Debug section.
	/// Nodes adding their own debug widgets without a pose/value output should override this too.
	/// </summary>
	internal virtual bool HasDebugContent => HasPoseOutput || HasValueOutput;

	/// <summary>
	/// Adds widgets to the Properties dock's Debug section. The base implementation shows
	/// the live pose or value readout; override to add node-specific widgets (e.g. a blend
	/// preview), calling <c>base.BuildDebugPanel</c> to keep the default readout.
	/// </summary>
	internal virtual void BuildDebugPanel( Sandbox.UI.Panel parent )
	{
		if ( HasPoseOutput )
			PoseDebug.BuildReadout( parent, this );
		else if ( HasValueOutput )
			ValueDebug.BuildReadout( parent, this );
	}

	/// <summary>
	/// A label to show in place of an output pin's name (e.g. a parameter node showing its
	/// live value), or null to keep the pin's normal name.
	/// </summary>
	internal virtual string LiveOutputLabel( string identifier ) => null;

	internal bool IsPoseLive => HasLiveDebugInfo
		&& LiveDebugInfo.IsActive
		&& LiveDebugInfo.Kind == GraphValueKind.Pose;

	[JsonIgnore, Hide, Browsable( false )]
	public GraphDebug.SyncEvent[] LiveSyncTrackEvents => _liveSyncTrackEvents;

	private GraphDebug.SyncEvent[] _liveSyncTrackEvents = [];

	[JsonIgnore, Hide, Browsable( false )]
	public string LiveSyncEventID { get; private set; } = "";

	[JsonIgnore, Hide, Browsable( false )]
	public bool HasLiveDebugValue { get; private set; }

	[JsonIgnore, Hide, Browsable( false )]
	public ValueDebugInfo LiveDebugValue { get; private set; }

	[JsonIgnore, Hide, Browsable( false )]
	public Color HighlightOutlineColor
	{
		get
		{
			if ( HasInvalidLiveHighlightOverride )
				return Color.Red;

			if ( !HasLiveDebugInfo )
				return default;

			if ( LiveDebugInfo.IsInitialized && !LiveDebugInfo.IsValid )
				return Color.Red;

			return LiveDebugInfo.IsActive ? new Color( 50f / 255f, 205f / 255f, 50f / 255f ) : default;
		}
	}

	[Hide, Browsable( false )]
	public Dictionary<string, float> HandleOffsets { get; set; } = new();

	public Node()
	{
		Identifier = Guid.NewGuid().ToString();
		RefreshMetadata();
	}

	internal void RefreshMetadata()
	{
		_displayInfo = GetTypeDisplayInfo( GetType() );
		DiscoverPlugs();
	}

	public void Update() => Changed?.Invoke();

	public bool SetLiveDebugInfo(
		bool hasInfo,
		GraphDebug.NodeInfo info,
		GraphDebug.SyncEvent[] syncTrackEvents = null,
		string syncEventID = "",
		bool hasDebugValue = false,
		ValueDebugInfo debugValue = default,
		bool forceInvalidHighlight = false )
	{
		syncTrackEvents ??= [];
		var eventsChanged = PoseDebug.UpdateEvents( ref _liveSyncTrackEvents, syncTrackEvents );

		if ( HasLiveDebugInfo == hasInfo
			&& LiveDebugInfo == info
			&& !eventsChanged
			&& LiveSyncEventID == syncEventID
			&& HasLiveDebugValue == hasDebugValue
			&& LiveDebugValue == debugValue
			&& HasInvalidLiveHighlightOverride == forceInvalidHighlight )
			return false;

		HasLiveDebugInfo = hasInfo;
		LiveDebugInfo = info;
		LiveSyncEventID = syncEventID;
		HasLiveDebugValue = hasDebugValue;
		LiveDebugValue = debugValue;
		HasInvalidLiveHighlightOverride = forceInvalidHighlight;
		return true;
	}

	public virtual Sandbox.UI.Menu CreateContextMenu( Window editor ) => null;

	protected void ReorderInput<T>( AnimPlugIn input, AnimPlugIn target, List<T> values, List<AnimPlugIn> plugs )
	{
		var sourceIndex = plugs.IndexOf( input );
		var targetIndex = plugs.IndexOf( target );
		if ( sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex )
			return;

		var value = values[sourceIndex];
		values.RemoveAt( sourceIndex );
		values.Insert( targetIndex, value );

		var plug = plugs[sourceIndex];
		plugs.RemoveAt( sourceIndex );
		plugs.Insert( targetIndex, plug );

		for ( var i = 0; i < plugs.Count; i++ )
			plugs[i].Info.Reindex( i );

		Update();
	}

	private sealed record PlugDefinition( PropertyInfo Property, Type InputType, Type OutputType );

	private static readonly ConcurrentDictionary<Type, PlugDefinition[]> _plugDefinitions = new();
	private static readonly ConcurrentDictionary<Type, DisplayInfo> _displayInfos = new();

	internal static DisplayInfo GetTypeDisplayInfo( Type type ) => _displayInfos.GetOrAdd( type, type => DisplayInfo.ForType( type ) );

	[EditorEvent.Hotload]
	internal static void InvalidateMetadataCache()
	{
		_plugDefinitions.Clear();
		_displayInfos.Clear();
	}

	/// <summary>
	/// Discovers [Input] and [Output] properties via reflection and creates plugs.
	/// </summary>
	private void DiscoverPlugs()
	{
		var inputs = new List<AnimPlugIn>();
		var outputs = new List<AnimPlugOut>();

		var definitions = _plugDefinitions.GetOrAdd( GetType(), type => type.GetProperties()
			.Select( property => new PlugDefinition( property,
				property.GetCustomAttribute<InputAttribute>() is { } input ? input.Type ?? typeof( object ) : null,
				property.GetCustomAttribute<OutputAttribute>() is { } output ? output.Type ?? typeof( object ) : null ) )
			.Where( definition => definition.InputType is not null || definition.OutputType is not null )
			.ToArray() );

		foreach ( var definition in definitions )
		{
			if ( definition.InputType is { } inputType )
			{
				var info = new AnimPlugInfo( definition.Property );
				inputs.Add( new AnimPlugIn( this, info, inputType ) );
			}

			if ( definition.OutputType is { } outputType )
			{
				var info = new AnimPlugInfo( definition.Property );
				outputs.Add( new AnimPlugOut( this, info, outputType ) );
			}
		}

		_propertyInputs = inputs;
		_propertyOutputs = outputs;
		_outputKind = GetOutputKind( Outputs.FirstOrDefault()?.Type );
	}

	private static GraphValueKind GetOutputKind( Type type ) => type switch
	{
		_ when type == typeof( BoolLink ) => GraphValueKind.Bool,
		_ when type == typeof( IDLink ) => GraphValueKind.Id,
		_ when type == typeof( FloatLink ) => GraphValueKind.Float,
		_ when type == typeof( VectorLink ) => GraphValueKind.Vector,
		_ when type == typeof( TargetLink ) => GraphValueKind.Target,
		_ when type == typeof( PoseLink ) => GraphValueKind.Pose,
		_ => GraphValueKind.Unknown
	};

	[AttributeUsage( AttributeTargets.Property )]
	public class InputAttribute : Attribute
	{
		public Type Type { get; }
		public InputAttribute( Type type = null ) => Type = type;
	}

	[AttributeUsage( AttributeTargets.Property )]
	public class OutputAttribute : Attribute
	{
		public Type Type { get; }
		public OutputAttribute( Type type = null ) => Type = type;
	}


	internal virtual GraphBuilder.Node Compile( Compiler compiler )
	{
		compiler.Error( $"{GetType().Name} does not implement compilation", this );
		return compiler.ConstDefault( Outputs.OfType<AnimPlugOut>().FirstOrDefault()?.Type ?? typeof( PoseLink ) );
	}

}

/// <summary>
/// Metadata for a plug — either wrapping a NodeInput property, or backed by
/// custom accessors for dynamic plugs.
/// </summary>
public class AnimPlugInfo
{
	public string Name => _namePrefix is null ? _name : $"{_namePrefix}{Index}";
	public Type Type { get; }
	internal string InputSection { get; }
	public PropertyInfo Property { get; }
	public int Index { get; private set; }

	private readonly string _name;
	private readonly string _namePrefix;
	private readonly Func<string> _title;
	private readonly Func<Node, NodeInput> _getInput;
	private readonly Action<Node, NodeInput> _setInput;

	public DisplayInfo DisplayInfo
	{
		get
		{
			var info = DisplayInfo.ForMember( Type );
			info.Name = _title();
			return info;
		}
	}

	public AnimPlugInfo( PropertyInfo property )
	{
		Property = property;
		InputSection = property.GetCustomAttribute<GroupAttribute>()?.Value;
		_name = property.Name;
		Type = property.PropertyType;

		var title = property.GetCustomAttribute<TitleAttribute>()?.Value ?? property.Name;
		_title = () => title;

		if ( property.PropertyType == typeof( NodeInput ) )
		{
			_getInput = node => (NodeInput)property.GetValue( node );
			_setInput = ( node, value ) => property.SetValue( node, value );
		}
	}

	public AnimPlugInfo( string name, Func<string> title, Func<Node, NodeInput> getInput, Action<Node, NodeInput> setInput )
	{
		_name = name;
		Type = typeof( NodeInput );
		_title = title;
		_getInput = getInput;
		_setInput = setInput;
	}

	public AnimPlugInfo( string namePrefix, int index, Func<int, string> title, Func<Node, int, NodeInput> getInput, Action<Node, int, NodeInput> setInput )
	{
		_namePrefix = namePrefix;
		Index = index;
		Type = typeof( NodeInput );
		_title = () => title( Index );
		_getInput = node => getInput( node, Index );
		_setInput = ( node, value ) => setInput( node, Index, value );
	}

	public void Reindex( int index ) => Index = index;

	public bool CanConnect => _getInput is not null;
	public NodeInput GetInput( Node node ) => _getInput?.Invoke( node ) ?? default;
	public void SetInput( Node node, NodeInput value ) => _setInput?.Invoke( node, value );
}

/// <summary>
/// Base plug record shared by inputs and outputs.
/// </summary>
public record AnimPlug( Node Node, AnimPlugInfo Info, Type ValueType )
{
	public Type Type => Node is RerouteNode reroute ? reroute.SourceOutput?.Type ?? typeof( object ) : ValueType;

	public string Identifier => Info.Name;
	public virtual DisplayInfo DisplayInfo => Info.DisplayInfo;
}

/// <summary>
/// Input plug that reads/writes NodeInput connections from node properties.
/// </summary>
public record AnimPlugIn( Node Node, AnimPlugInfo Info, Type ValueType ) : AnimPlug( Node, Info, ValueType )
{
	public AnimPlugOut ConnectedOutput
	{
		get => Info.CanConnect ? Node.GetConnectedOutput( Info.GetInput( Node ) ) : null;
		set => SetConnection( value );
	}

	/// <summary>Validate the entire reroute chain, excluding the wire about to be replaced.</summary>
	internal bool CanConnect( AnimPlugOut output )
	{
		if ( output == null || output.Node == Node || Node.Graph != output.Node.Graph ) return false;
		if ( Node is not RerouteNode && output.Node is not RerouteNode ) return Type == output.Type;

		var consumers = Node.Graph.Nodes.SelectMany( node => node.Inputs )
			.Where( input => input != this && input.ConnectedOutput?.Node is RerouteNode )
			.ToLookup( input => input.ConnectedOutput.Node );
		Type required = null;
		var visited = new HashSet<Node>();
		var pending = new Stack<AnimPlug>( [this, output] );
		while ( pending.TryPop( out var plug ) )
		{
			if ( plug == this && visited.Contains( Node ) ) return false;
			if ( plug.Node is not RerouteNode reroute )
			{
				required ??= plug.Type;
				if ( required != plug.Type ) return false;
				continue;
			}

			if ( !visited.Add( reroute ) ) continue;
			if ( reroute != Node && reroute.GetConnectedOutput( reroute.Input ) is {} source )
				pending.Push( source );
			foreach ( var input in consumers[reroute] ) pending.Push( input );
		}
		return true;
	}

	internal void SetConnection( AnimPlugOut value, bool replaceExisting = true )
	{
		if ( !Info.CanConnect )
			return;

		if ( value is null )
		{
			Info.SetInput( Node, default );
			return;
		}

		Info.SetInput( Node, new NodeInput
		{
			Identifier = value.Node.Identifier,
			Output = value.Identifier
		} );

		if ( !replaceExisting || value.AllowMultipleConnections || Node.Graph is not Data graph )
			return;

		var consumers = graph.Nodes.SelectMany( node => node.Inputs ).ToLookup( input => input.ConnectedOutput );
		var visited = new HashSet<Node>();
		AnimPlugIn keep = this;
		while ( keep is not null )
		{
			foreach ( var input in consumers[value] )
			{
				if ( input != keep )
					input.ConnectedOutput = null;
			}

			if ( keep.Node is not RerouteNode reroute || !visited.Add( reroute ) )
				break;

			value = reroute.Outputs.Single();
			keep = consumers[value].FirstOrDefault();
		}
	}

	public float? GetHandleOffset( string name )
	{
		return Node.HandleOffsets.TryGetValue( name, out var v ) ? v : null;
	}

	public void SetHandleOffset( string name, float? value )
	{
		if ( value is null ) Node.HandleOffsets.Remove( name );
		else Node.HandleOffsets[name] = value.Value;
	}
}

/// <summary>
/// Output plug. Lets the owning node override its displayed label - parameter nodes
/// substitute their live value for the pin name.
/// </summary>
public record AnimPlugOut( Node Node, AnimPlugInfo Info, Type ValueType ) : AnimPlug( Node, Info, ValueType )
{
	internal bool AllowMultipleConnections => Type != typeof( PoseLink ) && Type != typeof( LayerLink );

	public override DisplayInfo DisplayInfo
	{
		get
		{
			var info = base.DisplayInfo;
			if ( Node.LiveOutputLabel( Identifier ) is { } label )
				info.Name = label;
			return info;
		}
	}
}
