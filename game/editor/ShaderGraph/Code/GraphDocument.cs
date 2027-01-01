using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

/// <summary>
/// The editable asset. Keep the original objects so fields belonging to newer nodes,
/// extensions and older graph versions survive inspection and individual edits.
/// </summary>
internal sealed partial class GraphDocument : IShaderGraph
{
	private JsonObject Settings { get; }
	public GraphHistory History { get; } = new();
	public event Action<string> ShaderNodeChanged;
	public event Action<string> PreviewModelChanged;
	private readonly List<GraphNode> nodes;
	private readonly Dictionary<string, GraphNode> byId = new();
	public int NodeCount => byId.Count;
	private bool? hasFunctionCalls;
	internal bool HasFunctionCalls => hasFunctionCalls ??= nodes.Exists( n => n.Kind == "SubgraphNode" );
	internal IEnumerable<GraphNode> NodeModels => nodes;
	IEnumerable<GraphNode> IShaderGraph.Nodes => NodeModels;
	public IEnumerable<JsonObject> Nodes => nodes.Select( node => node.Export() );
	private readonly List<GraphNode> outputs = new();
	public IReadOnlyList<GraphNode> OutputNodes => outputs;
	// A damaged import can be inspected before the author chooses its surviving output.
	public GraphNode MaterialOutput => outputs.Count == 1 ? outputs[0] : null;
	GraphNode IShaderGraph.MaterialOutput => outputs.Count > 1 ? throw MultipleOutputs( outputs[0].Id ) : MaterialOutput;

	internal static GraphCompileException MultipleOutputs( string node ) =>
		GraphCompileException.At( node, null, "This graph has multiple output nodes. Select the output to keep and choose Keep this output in Properties." );

	private void Register( GraphNode model, bool prepareLayout = true )
	{
		var kind = model.Kind;
		if ( prepareLayout ) PrepareLayout( model );
		byId.Add( model.Id, model );
		// Pasted nodes can come from a different document. New IDs can also repair a missing wire.
		model.DependencyVisit = 0;
		dependencySource = null;
		childrenByParent = null;
		if ( kind == GroupType && model.GroupSource != model.Id ) History.UpdateInstances = UpdateInstances;
		if ( kind == "SubgraphNode" ) hasFunctionCalls = true;
		if ( kind == "SceneColor" ) sceneColorCount++;
		if ( kind == ChannelNodes.Append.Name ) (appends ??= new()).Add( model );
		if ( model.IsOutput ) outputs.Add( model );
		if ( kind is "SubgraphInput" or "FunctionResult" ) InterfaceChanged( model );
	}

	private static void PrepareLayout( GraphNode model )
	{
		var node = model.Data;
		Normalize( "Position" );
		if ( model.Kind == GroupType )
		{
			// Older groups stored children in the parent coordinate system. Capture the origin before placement.
			if ( node[ContentOrigin] == null )
			{
				node[ContentOrigin] = node["Position"]?.DeepClone() ?? GraphLayout.Encode( Vector2.Zero );
				model.InvalidateAsset();
			}
			else Normalize( ContentOrigin );
		}
		if ( model.Kind == "CommentNode" ) Normalize( "Size" );

		// Legacy arrays and objects share the engine's Vector2 decoder. Text can stay as authored.
		void Normalize( string key )
		{
			if ( node[key] is not (JsonArray or JsonObject) ) return;
			node[key] = GraphLayout.Encode( node[key].Deserialize<Vector2>() );
			model.InvalidateAsset();
		}
	}

	internal GraphDocument( JsonObject asset, bool prepareLayout = true, JsonElement originals = default )
	{
		Settings = asset;
		importedOptions = Options = ReadOptions( asset );
		assetDomain = ReadOption<AssetDomain>( asset["Domain"] ) ?? AssetDomain.Surface;
		IsSubgraph = asset["IsSubgraph"]?.GetValue<bool>() == true;
		UsesLegacyTextureKeys = asset["LegacyTextureKeys"]?.GetValue<bool>() == true;
		var entries = asset["nodes"] as JsonArray ?? throw new InvalidDataException( "Graph has no node list." );
		nodes = new( entries.Count );
		byId.EnsureCapacity( entries.Count );
		bool hasParents = false;
		bool hasOriginals = originals.ValueKind == JsonValueKind.Array;
		var source = hasOriginals ? originals.EnumerateArray() : default;
		foreach ( var entry in entries )
		{
			var node = entry?.AsObject() ?? throw new InvalidDataException( "Empty node." );
			var model = GraphNode.Read( node );
			if ( hasOriginals && source.MoveNext() ) model.FrozenFields = source.Current;
			if ( model.Kind == "SubgraphNode" ) model.ResolveFunction();
			Register( model, prepareLayout );
			nodes.Add( model );
			if ( prepareLayout && node[ParentKey] != null ) hasParents = true;
		}
		// Keep the original field order, but let the document own the node list.
		entries.Clear();
		asset["nodes"] = null;
		if ( hasParents ) RecoveredGroupMembers = RepairGroupHierarchy( byId );
	}

	// Finish decoding editor data on the file worker. The first layout and first
	// save can use the same typed values even when a cookie opens a nested group.
	internal void PrepareForEditor()
	{
		PrepareFunctionChecks( nodes.Where( n => n.Kind == "SubgraphNode" )
			.DistinctBy( n => n.FunctionPath, StringComparer.OrdinalIgnoreCase ) );
		PrepareWidths();
		_ = Preview;
		_ = ChildNodes( null );
		foreach ( var node in nodes )
		{
			_ = node.Position;
			if ( node.Kind == GroupType ) _ = node.DeclaredPorts;
			Freeze( node );
		}
	}

	// A caller snapshot depends on interface metadata as well as emitted code.
	private long nextNodeRevision;
	internal long NodeRevision => nextNodeRevision;
	internal long ParameterRevision { get; private set; }

	// Material editor metadata changes the exported source and its cache key.
	// A live preview has no material controls, so callers need no new shader.
	internal void MaterialChanged( GraphNode node )
	{
		node.SnapshotRevision = ++nextNodeRevision;
		if ( node.Kind == "SubgraphInput" )
		{
			RefreshFunctionArgument( node );
			return;
		}
		ParameterRevision++;
		if ( History.PendingEdit is {} edit ) edit.AffectsShader = true;
	}

	internal void NotifyShaderNodeChanged( GraphNode node, GraphHistory.PreviewEdit? value = null )
	{
		if ( node.Kind is GroupType or "CommentNode" ) return;
		// Preview value edits keep their declared widths, even when a toggle changes the allowed stage.
		InvalidateConnectionTypes( widthsChanged: value == null );
		if ( IsSubgraph && value == null && node.Kind != null && NodeCatalog.Find( node.Kind )?.HasImage == true )
			InterfaceChanged( node );
		if ( value == null && (node.SupportsMaterialSettings || node.Kind == "SubgraphInput") ) ParameterRevision++;
		History.MarkShaderChanged( node, value );
		node.SnapshotRevision = ++nextNodeRevision;
		var id = node.Id;
		// Edits outside the current upstream search cannot invalidate its visited nodes.
		if ( node.DependencyVisit == dependencyVisit ) dependencySource = null;
		ShaderNodeChanged?.Invoke( id );
	}

	private const string VersionKey = "ShaderGraphVersion";
	private const int CurrentVersion = 1;
	/// <summary>Import unversioned legacy assets in memory. Only an explicit save writes the upgrade.</summary>
	public static GraphDocument Parse( ReadOnlyMemory<byte> utf8, bool prepareLayout = true )
	{
		var root = JsonElement.Parse( utf8.Span );
		if ( root.ValueKind != JsonValueKind.Object ) throw new InvalidDataException( "Expected a shader graph object." );
		var asset = JsonObject.Create( root );
		var upgraded = UpgradeDraft( asset );
		if ( asset.ContainsKey( VersionKey ) &&
			(asset[VersionKey] is not JsonValue value || !value.TryGetValue<int>( out var version ) || version != CurrentVersion) )
			throw new InvalidDataException( $"Unsupported ShaderGraph version '{asset[VersionKey]}'." );

		// An unchanged node can be saved straight from the immutable input, even during an edit.
		JsonElement originals = default;
		if ( !asset.ContainsKey( VersionKey ) && asset["nodes"] is JsonArray legacyNodes )
			UpgradeLegacyNodes( asset, legacyNodes );
		else if ( !upgraded ) root.TryGetProperty( "nodes", out originals );

		// Older assets stored the unplugged TRS rotation as a quaternion, including assets
		// resaved before this node was supported. Its wired socket uses pitch/yaw/roll.
		if ( asset["nodes"] is JsonArray nodes )
			foreach ( var node in nodes.OfType<JsonObject>() )
				if ( node["DefaultRotation"] is {} rotation && (string)node["_class"] == "ApplyTrs" && node["DefaultAngles"] == null )
				{
					var angles = rotation.Deserialize<Rotation>().Angles();
					node["DefaultAngles"] = FormattableString.Invariant( $"{angles.pitch:R},{angles.yaw:R},{angles.roll:R}" );
					node.Remove( "DefaultRotation" );
					originals = default;
				}
		asset[VersionKey] = CurrentVersion;
		return new( asset, prepareLayout, originals );
	}

	public static GraphDocument Create( bool function = false ) => CreateDocument( function, AssetDomain.Surface );

	private static GraphDocument CreateDocument( bool function, AssetDomain domain )
	{
		var asset = new JsonObject { [VersionKey] = CurrentVersion, ["nodes"] = new JsonArray() };
		if ( function ) asset["IsSubgraph"] = true;
		if ( domain != AssetDomain.Surface ) asset["Domain"] = domain.ToString();
		if ( domain != AssetDomain.Sky )
			asset["PreviewSettings"] = new JsonObject { [nameof(PreviewState.ShowGround)] = true, [nameof(PreviewState.ShowSkybox)] = true };
		var document = new GraphDocument( asset );
		document.AddNode( function ? "FunctionResult" : "Result" );
		return document;
	}

	internal string RestoreOutput( bool function )
	{
		if ( outputs.Count != 0 ) throw new InvalidOperationException( "The graph already has an output." );
		var position = GraphLayout.OutputPosition( this );
		return AddNode( function ? "FunctionResult" : "Result", position: position ).Id;
	}

	public static GraphDocument CreateSky()
	{
		var doc = CreateDocument( false, AssetDomain.Sky );
		var direction = doc.AddNode( "SkyDirection", position: new( -600, 0 ) );
		var gradient = doc.AddNode( "SkyGradient", position: new( -300, 0 ) );
		doc.Connect( gradient.Id, "Direction", direction.Id, "Result" );
		doc.Connect( doc.MaterialOutput.Id, "Albedo", gradient.Id, "Result" );
		return doc;
	}

	public static GraphDocument CreatePostProcess()
	{
		var doc = CreateDocument( false, AssetDomain.PostProcess );
		var scene = doc.AddNode( "SceneColor", position: new( -240, 0 ) );
		doc.Connect( doc.MaterialOutput.Id, "Albedo", scene.Id, "Result" );
		return doc;
	}

	/// <summary>Only the canvas caption changes. Names used by material bindings and function calls are independent.</summary>
	internal void SetTitle( GraphNode node, string title )
	{
		title = string.IsNullOrWhiteSpace( title ) ? null : title.Trim();
		if ( node.Kind == "CommentNode" ) History.SetComment( node, node.Comment with { Title = title ?? "Untitled" } );
		else if ( node.Kind == GroupType )
		{
			foreach ( var group in GroupInstances( node ) ) group.SetTitle( this, title );
		}
		else node.SetTitle( this, title );
	}

	internal GraphNode AddNode( string type, string group = null, Vector2 position = default )
	{
		var model = CreateNode( type, group, position );
		InsertNode( model );
		return model;
	}

	// Build specialized nodes completely before insertion publishes their first change.
	private GraphNode CreateNode( string type, string group, Vector2 position )
	{
		var model = GraphNode.Create( type );
		var node = model.Data;
		model.Position = position;
		if ( type == "CustomSlang" ) node[GraphNode.NamedFunctionField] = true;
		if ( type == "FunctionResult" ) node["FunctionOutputs"] = new JsonArray();
		if ( type == "Color" ) SetColorDefaults( node );
		if ( type == "CommentNode" ) node["Color"] = nameof( CommentColor.Neutral );
		if ( group != null )
		{
			FindGroup( group );
			model.GroupId = group;
		}
		return model;
	}

	// A color is stored and compiled like a four-component constant. Start with opaque white.
	private static void SetColorDefaults( JsonObject node )
	{
		if ( !node.ContainsKey( "Value" ) ) node["Value"] = "1,1,1,1";
		if ( !node.ContainsKey( "UI" ) ) node["UI"] = new JsonObject { ["Type"] = nameof( NumericControl.Color ) };
	}

	private void Insert( JsonObject node ) => InsertNode( GraphNode.Read( node ) );

	internal void InsertNode( GraphNode model )
	{
		Register( model );
		nodes.Add( model );
		NotifyShaderNodeChanged( model );
		if ( History.Recording )
		{
			// Undo runs in reverse insertion order, including when a batch fails.
			var index = nodes.Count - 1;
			History.Record( () => Detach( model, index ), () => InsertNode( model ), model );
		}
	}

	private void Detach( GraphNode model, int index = -1 )
	{
		if ( index < 0 ) index = nodes.IndexOf( model );
		nodes.RemoveAt( index );
		byId.Remove( model.Id );
		childrenByParent = null;
		if ( model.Kind == "SubgraphNode" ) hasFunctionCalls = null;
		if ( model.Kind == "SceneColor" ) sceneColorCount--;
		if ( model.Kind == ChannelNodes.Append.Name && appends.Remove( model ) && appends.Count == 0 ) constraints = null;
		if ( model.IsOutput ) outputs.Remove( model );
		if ( model.Kind is "SubgraphInput" or "FunctionResult" ) InterfaceChanged( model );
		NotifyShaderNodeChanged( model );
		if ( History.Recording ) History.Record( () =>
		{
			nodes.Insert( index, model );
			Register( model, prepareLayout: false );
			NotifyShaderNodeChanged( model );
		}, () => Detach( model, index ), model );
	}

	/// <summary>Validate the result of a command that can replace several connections at once.</summary>
	internal void ApplyBatch( Action<GraphDocument> change )
	{
		change( this );
		History.FlushInstances();
		if ( DisconnectionError() is {} issue ) throw new InvalidDataException( $"{issue.Message} Affected node '{issue.Node}'." );
	}

	// A single-level removal can replay against the existing native canvas.
	internal void RemoveSelection( string[] ids, bool dissolve = false )
	{
		if ( History.PendingEdit is {} edit && ids.All( id => FindNode( id ).GroupId == edit.Level ) )
			edit.VisibleNodes = (edit.Level, ids, []);
		Remove( ids.Select( FindNode ), dissolve );
	}

	public void Remove( IEnumerable<GraphNode> selection, bool dissolve = false )
	{
		var removed = WithContents( selection ).ToHashSet();
		if ( removed.Count == 0 ) throw new ArgumentException( "Select at least one node." );
		if ( outputs.Count > 0 && outputs.All( removed.Contains ) )
			throw new ArgumentException( "The graph output must stay in its document." );

		// Descending indices remain valid through removal and replay. Each surviving wire is visited once.
		foreach ( var model in nodes )
		{
			if ( removed.Contains( model ) ) continue;
			if ( model.ParameterSource is {} id && byId.TryGetValue( id, out var parameter ) && removed.Contains( parameter ) )
				throw GraphCompileException.At( model.Id, null, "Remove this reference first or delete it with its parameter." );
			foreach ( var (port, wire) in model.Inputs )
			{
				if ( wire.Output == null || !byId.TryGetValue( wire.Node, out var source ) || !removed.Contains( source ) ) continue;
				if ( dissolve && DissolveSource( source, wire.Output, removed ) is {} upstream )
					RestoreConnection( model.Id, port, upstream.Node, upstream.Output );
				else
					SetWire( model, port, null );
			}
		}
		for ( int i = nodes.Count - 1; i >= 0; i-- )
			if ( removed.Contains( nodes[i] ) ) Detach( nodes[i], i );
	}

	public GraphNode FindNode( string id )
	{
		if ( id == null ) throw new ArgumentException( "A node ID is required." );
		return byId.TryGetValue( id, out var node ) ? node : throw new InvalidDataException( $"Unknown node '{id}'." );
	}

	public bool Contains( string id ) => byId.ContainsKey( id );
	public GraphNode FindNodeOrDefault( string id ) => byId.GetValueOrDefault( id );

	internal ShaderInput FindEditableInput( GraphNode node, string port ) =>
		Describe( node )?.EditableInput( port );

	public ShaderInput EditableInput( GraphNode node, string port ) =>
		FindEditableInput( node, port )
		?? throw new ArgumentException( $"No editable numeric input named {port}." );

	public void SetInput( GraphNode node, string port, float[] values ) => SetInput( node, EditableInput( node, port ), values );

	public void SetInput( GraphNode model, ShaderInput input, ReadOnlySpan<float> values )
	{
		var port = input.Name;
		if ( model.Source( port ).HasValue ) throw new ArgumentException( $"Disconnect {port} before changing its default." );
		if ( values.Length != input.Width || !GraphNumbers.AreFinite( values ) )
			throw new ArgumentException( $"Supply {input.Width} finite components for {port}." );
		if ( input.MaxIndex is int max && float.IsInteger( values[0] ) )
		{
			History.SetInput( this, model, input, [Math.Clamp( values[0], 0, max )] );
			return;
		}
		if ( input.IsInteger && !ShaderInput.ValidIntegers( values, input.IsIndex ) )
		{
			// A vector edit can leave an older fractional component untouched.
			Span<float> old = stackalloc float[input.Width];
			model.ReadValues( input, old );
			for ( int i = 0; i < values.Length; i++ )
			{
				if ( ShaderInput.ValidIntegers( values.Slice( i, 1 ), input.IsIndex ) ) continue;
				if ( input.Width > 1 && input.IntegerDisplay?.Invoke( old[i] ) == values[i] ) continue;
				throw new ArgumentException( $"Supply {(input.IsIndex ? "non-negative " : "")}integers for {port}." );
			}
		}
		History.SetInput( this, model, input, values );
	}

	public void ResetInput( GraphNode model, ShaderInput input )
	{
		if ( model.Source( input.Name ).HasValue ) throw new ArgumentException( $"Disconnect {input.Name} before resetting its default." );
		History.SetInput( this, model, input, default );
	}

	internal void NotifyInputChanged( GraphNode model, ShaderInput input )
	{
		if ( model.Kind == "SubgraphInput" ) RefreshFunctionArgument( model );
		// A function argument can inherit a changing default from another document.
		bool numeric = !input.IsFunctionArgument && input.NumericDefault.HasValue;
		NotifyShaderNodeChanged( model, numeric ? new( Input: input ) : null );
	}

	internal bool CanEditChoice( GraphNode node, ShaderChoice choice )
	{
		if ( choice == SurfaceCompiler.SourceChoice ) return IsSubgraph && TextureKey( node.TextureName ) != null;
		if ( choice == SurfaceCompiler.Switch ) return HasSurfaceSettings && !node.UsesRenderAttribute && !string.IsNullOrWhiteSpace( node.ParameterName );
		return true;
	}

	public void SetChoice( GraphNode model, string name, string value )
	{
		var definition = Describe( model );
		var choice = definition?.FindChoice( name ) ?? throw new ArgumentException( $"This node has no choice named '{name}'." );
		var index = choice.Index( value );
		if ( index != choice.DefaultIndex && !CanEditChoice( model, choice ) )
			throw GraphCompileException.At( model.Id, name, choice == SurfaceCompiler.SourceChoice
				? "Choose a named texture in a function graph." : "Choose a named surface switch and disable Render attribute." );
		if ( choice == ChannelNodes.Mask && index >= 0 && appends is { Count: > 0 } )
		{
			var current = definition.ResultWidth;
			var width = choice.Options[index].Length;
			if ( width > current ) Widths.CheckResize( model.Id, current, width );
		}
		model.SetChoice( this, choice, index );
	}

	public void SetToggle( GraphNode model, string name, bool enabled )
	{
		var toggle = Describe( model )?.Toggle;
		if ( toggle == null || name != toggle.Name ) throw new ArgumentException( $"Unknown toggle '{name}'." );
		model.SetToggle( this, toggle, enabled );
	}

	public void SetImage( GraphNode node, GraphAssets.ImagePick image )
	{
		if ( Describe( node )?.HasImage != true ) throw new ArgumentException( "Choose a node with an image input." );
		if ( image.DimensionError( node.Kind ) is {} error )
			throw new ArgumentException( error );
		node.SetImage( this, image.Path );
	}

	/// <summary>Replace only the unreadable field. Undo restores the original import verbatim.</summary>
	internal void RepairValue( GraphNode node, ShaderInput input )
	{
		History.PendingEdit.RepairsValue = true;
		if ( input != null ) ResetInput( node, input );
		else if ( node.Kind == "ColorRamp" ) SetRamp( node, GraphNode.DefaultRamp );
		else SetConstant( node, new float[Describe( node ).ConstantWidth] );
	}

	public void SetConstant( GraphNode node, float[] values )
	{
		var width = NodeCatalog.Find( node.RequireKind() )?.ConstantWidth ?? 0;
		if ( width == 0 ) throw new ArgumentException( "Values can only be assigned to a numeric constant." );
		SetConstantComponents( node, width, values );
	}

	internal void SetConstantComponents( GraphNode node, int width, ReadOnlySpan<float> values )
	{
		if ( values.Length != width || !GraphNumbers.AreFinite( values ) )
			throw new ArgumentException( $"Supply {width} finite numeric component{(width == 1 ? "" : "s")} for Value." );
		if ( node.IsIntegerConstant && !ShaderInput.ValidIntegers( values ) )
			throw new ArgumentException( "Supply whole numbers for an integer parameter." );
		History.SetConstant( this, node, values );
	}

	public static string Required( JsonObject data, string key ) => data[key]?.GetValue<string>()
		?? throw new InvalidDataException( $"Missing {key}." );
}
