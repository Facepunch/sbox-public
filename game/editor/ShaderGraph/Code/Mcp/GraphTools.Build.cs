using Editor.Mcp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sandbox;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
	public sealed class NodeSpec : NodeValues
	{
		public required string Key { get; init; }
		public required string Type { get; init; }
		public float? X { get; init; }
		public float? Y { get; init; }
		public string Group { get; init; }
	}

	[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
	public sealed record MaterialSpec( string Name = null, bool? Attribute = null, string Group = null, int? Priority = null );

	// The engine accepts omitted stop fields and unreadable colors as zero. Require both
	// fields at the MCP boundary so a typo cannot silently erase a gradient.
	[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
	public sealed class GradientSpec
	{
		[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
		public readonly struct ColorStop
		{
			[JsonPropertyName( "t" )] public required float Time { get; init; }
			[JsonPropertyName( "c" ), Description( "A color name, hex swatch or RGBA components as a string or array." )]
			public required JsonNode Value { get; init; }
		}

		[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
		public readonly struct AlphaStop
		{
			[JsonPropertyName( "t" )] public required float Time { get; init; }
			[JsonPropertyName( "a" )] public required float Value { get; init; }
		}

		public Gradient.BlendMode Blend { get; init; }
		public ColorStop[] Color { get; init; }
		public AlphaStop[] Alpha { get; init; }

		internal Gradient ToGradient()
		{
			if ( Color == null && Alpha == null ) throw new ArgumentException( "Supply color or alpha stops." );
			return new Gradient
			{
				Blending = Blend,
				Colors = [.. (Color ?? []).Select( ReadColor )],
				Alphas = [.. (Alpha ?? []).Select( stop => new Gradient.AlphaFrame( stop.Time, stop.Value ) )]
			};
		}

		private static Gradient.ColorFrame ReadColor( ColorStop stop, int index )
		{
			var color = GraphNumbers.ReadColor( stop.Value )
				?? throw new ArgumentException( $"Invalid color at color[{index}]. Use a color name, hex or RGBA components." );
			return new( stop.Time, color );
		}
	}

	[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
	public class NodeValues
	{
		public float[] Values { get; init; }
		public MaterialSpec Material { get; init; }
		[Description( "Color Ramp stops. Use color entries with t and c (RGBA), alpha entries with t and a, and blend Linear or Stepped." )]
		public GradientSpec Gradient { get; init; }
		public NumericControl? Control { get; init; }
		public float? Minimum { get; init; }
		public float? Maximum { get; init; }
		public string Axis { get; init; }
		public float? Step { get; init; }
		public Dictionary<string, float[]> Inputs { get; init; }
		public string TextureName { get; init; }
		public bool? TextureAttribute { get; init; }
		public string TextureSuffix { get; init; }
		public string DefaultColor { get; init; }
		public string[] ResetInputs { get; init; }
		public Dictionary<string, string> Choices { get; init; }
		public Dictionary<string, bool> Toggles { get; init; }

		internal bool ChangesBinding => Material?.Name != null || Material?.Attribute != null || TextureName != null || TextureAttribute != null;
	}

	[JsonUnmappedMemberHandling( JsonUnmappedMemberHandling.Disallow )]
	public sealed class ConnectionSpec
	{
		public required string To { get; init; }
		public required string Input { get; init; }
		public string From { get; init; }
		/// <summary>Defaults to the source's sole output or its Result socket.</summary>
		public string Output { get; init; }
	}

	public sealed record NodePosition( [property: JsonRequired] string Node, [property: JsonRequired] float X, [property: JsonRequired] float Y );

	/// <summary>Arrange existing nodes or groups in one undo step. Coordinates are absolute within each node's parent graph level.</summary>
	[McpTool( "shadergraph_move_nodes" )]
	public static Task<string> MoveNodesAsync( string path, string revision, NodePosition[] positions ) =>
		EditAsync( path, revision, doc => Move( doc, positions ), movedNodes: ValidatePositions( positions ) );

	public static string MoveNodes( string path, string revision, NodePosition[] positions ) =>
		Edit( path, revision, doc => Move( doc, positions ), movedNodes: ValidatePositions( positions ) );

	private static HashSet<string> ValidatePositions( NodePosition[] positions )
	{
		if ( positions is not { Length: > 0 } ) throw new ArgumentException( "Supply at least one node position." );
		var moved = new HashSet<string>( positions.Length );
		foreach ( var p in positions )
		{
			if ( string.IsNullOrWhiteSpace( p?.Node ) || !moved.Add( p.Node ) )
				throw new ArgumentException( "Supply each node ID once." );
			if ( !float.IsFinite( p.X ) || !float.IsFinite( p.Y ) ) throw new ArgumentException( "Use finite canvas coordinates." );
		}
		return moved;
	}

	private static void Move( GraphDocument doc, NodePosition[] positions )
	{
		foreach ( var p in positions )
			doc.History.Move( doc.FindNode( p.Node ), new( p.X, p.Y ) );
	}

	/// <summary>Add, update, remove and wire nodes in one undo step. Updates maps existing IDs to the same fields as new nodes.
	/// Use a new node's Key or an existing ID for wire endpoints. Omit From to disconnect. Group places a node inside an existing group ID. Omit both coordinates for automatic layout.
	/// Values sets a numeric constant. Control selects Auto, Slider or Color. Minimum and Maximum imply Slider. Axis limits the change to X, Y, Z or W. Step sets the editing increment.
	/// Material sets Name, Attribute, Group and Priority on constants, textures and Branch. Omitted fields keep their values. An empty Name removes the binding. Gradient sets Color Ramp stops.
	/// Inputs maps socket names to component arrays. ResetInputs restores defaults. Disconnect a wired input in the same batch to set its default. Choices and Toggles map option names to enum names and booleans.
	/// Images maps keys or IDs to mounted texture paths. An empty path clears the image. DefaultColor accepts hex RGBA or a color name. TextureSuffix sets the filename suffix.</summary>
	[McpTool( "shadergraph_build_nodes" )]
	public static async Task<object> BuildNodesAsync( string path, string revision, NodeSpec[] nodes = null, ConnectionSpec[] connections = null, string[] remove = null, Dictionary<string, string> images = null, Dictionary<string, NodeValues> updates = null )
	{
		var absolute = GraphAssets.Resolve( path );
		Dictionary<string, GraphAssets.ImagePick> picks = null;
		if ( images is { Count: > 0 } )
		{
			var loaded = await Task.WhenAll( images.Select( async pair =>
			{
				try { return (pair.Key, Pick: await GraphAssets.LoadImagePick( pair.Value )); }
				catch ( ArgumentException e ) { throw new ArgumentException( $"Image for '{pair.Key}': {e.Message}", e ); }
			} ) );
			picks = loaded.ToDictionary( item => item.Key, item => item.Pick );
		}
		Dictionary<string, string> ids = null;
		var next = await EditAsync( absolute, revision, doc =>
		{
			ids = new( StringComparer.Ordinal );
			ApplyNodes( doc, nodes, connections, remove, ids, picks, updates );
		} );
		return new { revision = next, ids };
	}

	public static object BuildNodes( string path, string revision, NodeSpec[] nodes = null, ConnectionSpec[] connections = null, string[] remove = null ) =>
		BuildNodes( path, revision, nodes, connections, remove, null, null );

	private static object BuildNodes( string path, string revision, NodeSpec[] nodes, ConnectionSpec[] connections, string[] remove, Dictionary<string, GraphAssets.ImagePick> picks, Dictionary<string, NodeValues> updates )
	{
		var ids = new Dictionary<string, string>( StringComparer.Ordinal );
		var next = Edit( path, revision, doc => ApplyNodes( doc, nodes, connections, remove, ids, picks, updates ) );
		return new { revision = next, ids };
	}

	private static void ApplyNodes( GraphDocument doc, NodeSpec[] nodes, ConnectionSpec[] connections, string[] remove, Dictionary<string, string> ids, Dictionary<string, GraphAssets.ImagePick> picks, Dictionary<string, NodeValues> updates )
	{
		if ( nodes is not { Length: > 0 } && connections is not { Length: > 0 } && remove is not { Length: > 0 } && picks == null && updates is not { Count: > 0 } )
			throw new ArgumentException( "Supply nodes to add, update or remove, connections to edit, or images to assign." );

		GraphDocument.BatchKeys keys = null;
		bool Replacing( string id ) => updates?.GetValueOrDefault( id )?.ChangesBinding == true;

		// A wired default becomes editable once the batch has removed its connection.
		List<(GraphNode Node, string Port, float[] Values)> wiredDefaults = null;
		var unplaced = new List<GraphNode>();
		if ( remove is { Length: > 0 } ) doc.Remove( remove.Select( doc.FindNode ) );

		for ( int i = 0; i < (nodes?.Length ?? 0); i++ )
		{
			var spec = nodes[i];
			if ( string.IsNullOrWhiteSpace( spec?.Key ) || ids.ContainsKey( spec.Key ) || doc.Contains( spec.Key ) )
				throw new ArgumentException( $"nodes[{i}] needs a unique, nonempty key. Received '{spec?.Key}'." );
			try
			{
				var node = CreateNode( doc, spec.Type, spec.X, spec.Y, spec.Group );
				if ( spec.X == null && spec.Y == null ) unplaced.Add( node );
				ApplyValues( node, spec );
				ids.Add( spec.Key, node.Id );
			}
			catch ( Exception e ) when ( e is ArgumentException or InvalidDataException or GraphCompileException )
			{
				throw PropertyError( $"nodes[{i}] '{spec.Key}' ({spec.Type})", e );
			}
		}

		if ( updates != null )
			foreach ( var (id, values) in updates )
			{
				if ( values == null ) throw new ArgumentException( $"Supply property values for '{id}'." );
				try { ApplyValues( doc.FindNode( id ), values ); }
				catch ( Exception e ) when ( e is ArgumentException or InvalidDataException or GraphCompileException )
				{
					throw PropertyError( $"Update for '{id}'", e );
				}
			}

		if ( picks != null )
			foreach ( var (key, pick) in picks )
			{
				try { doc.SetImage( doc.FindNode( ids.GetValueOrDefault( key, key ) ), pick ); }
				catch ( Exception e ) when ( e is ArgumentException or InvalidDataException or GraphCompileException )
				{
					throw PropertyError( $"Image for '{key}'", e );
				}
			}

		for ( int i = 0; i < (connections?.Length ?? 0); i++ )
		{
			var wire = connections[i];
			if ( string.IsNullOrWhiteSpace( wire?.To ) || string.IsNullOrWhiteSpace( wire.Input ) )
				throw new ArgumentException( $"connections[{i}] needs a destination node and input socket." );
			var source = string.IsNullOrEmpty( wire.From ) ? null : ids.GetValueOrDefault( wire.From, wire.From );
			try { doc.Connect( ids.GetValueOrDefault( wire.To, wire.To ), wire.Input, source, wire.Output ); }
			catch ( InvalidDataException e )
			{
				throw new InvalidDataException( $"connections[{i}] targeting '{wire.To}.{wire.Input}': {e.Message}", e );
			}
		}
		if ( wiredDefaults != null )
			foreach ( var (node, port, components) in wiredDefaults )
			{
				try { ApplyDefault( node, port, components ); }
				catch ( Exception e ) when ( e is ArgumentException or InvalidDataException or GraphCompileException )
				{
					throw PropertyError( $"Update for '{node.Id}.{port}'", e );
				}
			}
		if ( unplaced.Count > 0 ) GraphLayout.PlaceNodes( doc, unplaced );

		// A batch confined to new siblings can reuse the canvas insertion and undo path.
		bool IsInternalWire( ConnectionSpec wire ) =>
			ids.ContainsKey( wire.To ) && (string.IsNullOrEmpty( wire.From ) || ids.ContainsKey( wire.From ));
		if ( doc.History.Recording && ids.Count > 0 && remove is not { Length: > 0 } && updates is not { Count: > 0 }
			&& nodes.All( n => n.Group == nodes[0].Group ) && (picks == null || picks.Keys.All( ids.ContainsKey ))
			&& (connections == null || connections.All( IsInternalWire )) )
			doc.History.NoteInsertion( nodes[0].Group, ids.Values );

		void ApplyValues( GraphNode model, NodeValues spec )
		{
			if ( spec.Control.HasValue || spec.Minimum.HasValue || spec.Maximum.HasValue || spec.Axis != null )
				doc.SetParameterControl( model, spec.Control ?? NumericControl.Slider, spec.Minimum, spec.Maximum, spec.Axis );
			if ( spec.Step is {} step ) doc.SetParameterStep( model, step );
			if ( spec.Gradient is {} gradient ) doc.SetRamp( model, gradient.ToGradient() );
			if ( spec.ChangesBinding )
			{
				if ( (nodes?.Length ?? 0) + (updates?.Count ?? 0) > 1 ) keys ??= new( doc, Replacing );
				ApplyBinding( doc, model, spec, keys );
			}
			if ( spec.Material is {} material && (material.Group != null || material.Priority.HasValue) )
				doc.SetMaterialGroup( model, material.Group, material.Priority );
			if ( spec.TextureSuffix != null ) doc.SetTextureSuffix( model, spec.TextureSuffix );
			if ( spec.DefaultColor != null ) doc.SetTextureDefault( model, ParseTextureColor( spec.DefaultColor ) );
			if ( spec.Values != null ) doc.SetConstant( model, spec.Values );
			if ( spec.Choices != null )
				foreach ( var (name, value) in spec.Choices ) doc.SetChoice( model, name, value );
			if ( spec.Toggles != null )
				foreach ( var (name, enabled) in spec.Toggles ) doc.SetToggle( model, name, enabled );
			if ( spec.Inputs != null )
				foreach ( var (port, components) in spec.Inputs )
					SetDefault( port, components ?? throw new ArgumentException( $"Supply components for {port} or use ResetInputs." ) );
			if ( spec.ResetInputs != null )
				foreach ( var port in spec.ResetInputs )
				{
					if ( string.IsNullOrWhiteSpace( port ) ) throw new ArgumentException( "Supply a socket name in ResetInputs." );
					if ( spec.Inputs?.ContainsKey( port ) == true ) throw new ArgumentException( $"Choose either Inputs or ResetInputs for {port}." );
					SetDefault( port, null );
				}

			void SetDefault( string port, float[] components )
			{
				if ( connections is { Length: > 0 } && model.Source( port ).HasValue )
					(wiredDefaults ??= new()).Add( (model, port, components) );
				else ApplyDefault( model, port, components );
			}
		}

		void ApplyDefault( GraphNode model, string port, float[] components )
		{
			if ( components == null ) doc.ResetInput( model, doc.EditableInput( model, port ) );
			else doc.SetInput( model, port, components );
		}
	}

	private static void ApplyBinding( GraphDocument doc, GraphNode node, NodeValues spec, GraphDocument.BatchKeys keys )
	{
		var material = spec.Material;
		if ( spec.TextureName != null || spec.TextureAttribute.HasValue )
		{
			if ( material?.Name != null || material?.Attribute != null )
				throw new ArgumentException( "Use either Material or TextureName and TextureAttribute for the texture binding." );
			doc.SetTextureName( node, spec.TextureName ?? node.TextureName, spec.TextureAttribute, keys );
			return;
		}

		var type = NodeCatalog.Find( node.Kind );
		var current = node.BindingName( type );
		var name = material.Name ?? current;
		if ( material.Attribute == true && string.IsNullOrWhiteSpace( name ) )
			throw new ArgumentException( "Name the parameter before exposing it as a render attribute." );

		if ( type?.HasImage == true ) doc.SetTextureName( node, name, material.Attribute, keys );
		else doc.SetMaterialParameter( node, name, material.Attribute ?? (current != null && node.UsesRenderAttribute), keys );
	}

	// Use the caller's batch key in the message. A newly allocated node ID disappears on rollback.
	private static Exception PropertyError( string location, Exception error )
	{
		if ( error is GraphCompileException graph )
		{
			var diagnostic = graph.Diagnostic;
			var field = diagnostic.Socket is {} socket ? $" ({socket})" : "";
			return new GraphCompileException( diagnostic with { Message = $"{location}{field}: {diagnostic.Message}" } );
		}
		return new ArgumentException( $"{location}: {error.Message}", error );
	}
}
