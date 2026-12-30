using Editor.Graphs;
using Editor.Mcp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>Headless edits share an open tab's undo history. Each mutation returns the revision for the next edit.</summary>
public static partial class GraphTools
{
	/// <summary>Create a Surface, Sky or PostProcess graph and its sibling shader under the project's Assets folder. A new post-process passes scene color through.</summary>
	[McpTool( "shadergraph_create" )]
	public static async Task<object> CreateAsync( string path, string domain = "Surface" )
	{
		var doc = NewGraph( path, domain );
		return new { revision = await GraphAssets.CreateAsync( GraphAssets.Resolve( path ), doc ), output = doc.MaterialOutput.Id };
	}

	public static object Create( string path, string domain = "Surface" )
	{
		var doc = NewGraph( path, domain );
		return new { revision = GraphAssets.Save( GraphAssets.Resolve( path ), doc, null ).Revision, output = doc.MaterialOutput.Id };
	}

	private static GraphDocument NewGraph( string path, string domain )
	{
		if ( !path.EndsWith( ".shdrgrph", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( "Use a .shdrgrph filename." );
		return domain?.ToLowerInvariant() switch
		{
			"surface" => GraphDocument.Create(),
			"sky" => GraphDocument.CreateSky(),
			"postprocess" => GraphDocument.CreatePostProcess(),
			_ => throw new ArgumentException( "Choose Surface, Sky or PostProcess." )
		};
	}

	/// <summary>Inspect a graph, including unsaved tab edits. Use includeNodes=false to get its revision and output ID without reading every node.
	/// Domain identifies Surface, Sky, PostProcess or Function. Undo and redo name the available actions.
	/// If output is null, outputNodes lists the candidates for repair. Inspect the output ID with shadergraph_inspect_node for its sockets.
	/// When pendingEdit has a message, inspect again after the editor finishes its change.</summary>
	[McpTool.ReadOnly( "shadergraph_inspect" )]
	public static Task<object> InspectAsync( string path, bool includeNodes = true ) =>
		InspectAsync( path, graph => DescribeGraph( graph, includeNodes ), includeNodes );

	public static object Inspect( string path, bool includeNodes = true ) => DescribeGraph( Read( path, includeNodes ), includeNodes );

	private static object DescribeGraph( GraphRead graph, bool includeNodes )
	{
		var (doc, revision, unsaved, pendingEdit) = graph;
		var settings = doc.HasSurfaceSettings
			? new { shadingModel = doc.ShadingModel.ToString(), blendMode = doc.BlendMode.ToString(), renderFace = doc.RenderFace.ToString() } : null;
		return new
		{
			revision, unsaved, pendingEdit, settings, output = doc.MaterialOutput?.Id,
			domain = doc.DomainName,
			undo = graph.Actions.Undo, redo = graph.Actions.Redo,
			availablePreviewChannels = doc.MaterialOutput?.Kind == "FunctionResult" ? doc.PreviewMaterial.Inputs : null,
			outputNodes = doc.OutputNodes.Select( n => n.Id ).ToArray(),
			nodeCount = doc.NodeCount, recoveredGroupMembers = doc.RecoveredGroupMembers,
			nodes = includeNodes ? doc.Nodes.ToArray() : null
		};
	}

	/// <summary>Set surface shading (Lit, Unlit or Advanced) blending (Opaque, Masked or Translucent) and render face (Front, Both or Dynamic). Omitted settings keep their current value.</summary>
	[McpTool( "shadergraph_set_surface" )]
	public static Task<string> SetSurface( string path, string revision, string shadingModel = null, string blendMode = null, string renderFace = null )
	{
		static T Parse<T>( string name ) where T : struct, Enum =>
			Enum.TryParse<T>( name, true, out var result ) && string.Equals( result.ToString(), name, StringComparison.OrdinalIgnoreCase ) && Enum.IsDefined( result )
				? result : throw new ArgumentException( $"Choose one of {string.Join( ", ", Enum.GetNames<T>() )}." );

		ShadingModel? shading = shadingModel == null ? null : Parse<ShadingModel>( shadingModel );
		BlendMode? blend = blendMode == null ? null : Parse<BlendMode>( blendMode );
		RenderFace? faces = renderFace == null ? null : Parse<RenderFace>( renderFace );
		return EditAsync( path, revision, doc => doc.SetSurface( shading, blend, faces ),
			port: shading.HasValue ? nameof( ShadingModel ) : blend.HasValue ? nameof( BlendMode ) : nameof( RenderFace ) );
	}

	private sealed record GraphRead( GraphDocument Document, string Revision, bool Unsaved, string PendingEdit )
	{
		public (string Undo, string Redo) Actions { get; init; } = PendingEdit == null ? Document.History.ActionNames : default;

		public object[] OutputPins( GraphDocument.GroupBoundary boundary ) => boundary.OutputPins.Select( pin =>
			new { pin.Node, pin.Port, pin.Label, pin.Width, pin.Description, resolvedWidth = Document.ConnectionWidth( pin.Node, pin.Port, pin.Width ) } ).ToArray();
	}

	// Closed documents belong to the worker. An open tab's live document belongs to the editor thread.
	private static async Task<T> InspectAsync<T>( string path, Func<GraphRead, T> describe, bool placeNodes = true )
	{
		var absolute = GraphAssets.Resolve( path );
		if ( ReadOpen( absolute ) is {} open ) return describe( open );
		T result;
		try { result = await Task.Run( () => describe( ReadFile( absolute, placeNodes ) ) ); }
		catch ( Exception ) when ( ReadOpen( absolute ) is {} opened ) { return describe( opened ); }
		return ReadOpen( absolute ) is {} current ? describe( current ) : result;
	}

	private static GraphRead Read( string path, bool placeNodes = true )
	{
		var absolute = GraphAssets.Resolve( path );
		return ReadOpen( absolute ) ?? ReadFile( absolute, placeNodes );
	}

	private static GraphRead ReadOpen( string path ) => ShaderGraphWindow.FindOpenGraph( path ) is {} page
		? new( page.Document, page.CurrentRevision, page.Dirty, page.PendingEdit ) : null;

	private static GraphRead ReadFile( string path, bool placeNodes )
	{
		var file = GraphAssets.Load( path, placeNodes );
		return new( file.Document, file.Revision, false, null ) { Actions = GraphAssets.RecentActions( path, file.Revision ) };
	}

	/// <summary>Save the inspected revision, including unsaved editor changes, and generate the sibling shader for a surface.</summary>
	[McpTool( "shadergraph_save" )]
	public static Task<string> SaveAsync( string path, string revision ) =>
		SaveRevisionAsync( GraphAssets.Resolve( path ), revision );

	/// <summary>Copy the inspected revision, including unsaved tab edits, to a new project asset of the same type.
	/// Returns the copy's revision. Surface graphs also create their generated shader beside the copy.</summary>
	[McpTool( "shadergraph_save_as" )]
	public static Task<string> SaveAs( string path, string revision, string destination )
	{
		var source = GraphAssets.Resolve( path );
		destination = GraphAssets.Resolve( destination );
		GraphAssets.CheckCopyPath( source, destination );
		if ( File.Exists( destination ) ) throw new IOException( "Choose a new filename for the copy." );
		return SaveRevisionAsync( source, revision, destination );
	}

	private static async Task<string> SaveRevisionAsync( string source, string revision, string destination = null )
	{
		async Task<string> SaveTab( GraphPage page )
		{
			page.CheckRevision( revision );
			var saved = destination == null ? await page.SaveAsync() : (await GraphAssets.SaveAs( page, destination, null ))?.Graph;
			return saved ?? throw new IOException( "The save was superseded. Inspect the graph again." );
		}

		if ( await ShaderGraphWindow.FindEditTarget( source ) is {} open ) return await SaveTab( open );
		if ( destination == null ) return await GraphAssets.EditFileAsync( source, revision, GraphAssets.Command.Save );
		var (asset, output) = await Task.Run( () =>
		{
			var document = GraphAssets.LoadRevision( source, revision );
			var asset = document.SerializeUtf8();
			return (asset, GraphAssets.Prepare( destination, asset, document.History.Version, document ));
		} );
		// A tab opened during preparation now owns the document's revision and save history.
		if ( ShaderGraphWindow.FindOpenGraph( source ) is {} opened ) return await SaveTab( opened );
		if ( ShaderGraphWindow.FindOpenGraph( destination ) != null )
			throw new IOException( "Close the destination graph before replacing it." );
		await GraphAssets.PublishAsync( destination, null, asset, output );
		return output.Revision;
	}

	public static string Save( string path, string revision )
	{
		var absolute = GraphAssets.Resolve( path );
		if ( ShaderGraphWindow.FindOpenGraph( absolute ) is {} page ) return page.SaveRevision( revision );
		return GraphAssets.EditFile( absolute, revision, GraphAssets.Command.Save );
	}

	/// <summary>Discover operations, sockets and constants. Parameters include help for declared inputs. InputDescriptions and OutputDescriptions give additional help by saved socket name. Supply a graph path for its node picker, and an optional search by name, alias, category or description. Supply node and exactly one input or output to find nodes that connect there. connectingPort is the suggested socket on the new node.</summary>
	[McpTool.ReadOnly( "shadergraph_node_types" )]
	public static Task<object> NodeTypesAsync( string filter = null, string path = null, string node = null, string input = null, string output = null ) =>
		path == null ? Task.FromResult( DescribeTypes( null, filter, node, input, output ) )
			: InspectAsync( path, graph => DescribeTypes( graph, filter, node, input, output ), placeNodes: false );

	public static object NodeTypes( string filter = null, string path = null, string node = null, string input = null, string output = null ) =>
		DescribeTypes( path == null ? null : Read( path, false ), filter, node, input, output );

	private static object DescribeTypes( GraphRead graph, string filter, string node, string input, string output )
	{
		var nodes = graph == null ? NodeCatalog.Creatable : NodeCatalog.ForGraph( graph.Document );
		var socket = input ?? output;
		int width = 0;
		if ( node != null || socket != null )
		{
			if ( graph == null || node == null || (input == null) == (output == null) )
				throw new ArgumentException( "Supply a graph path, a node ID and exactly one input or output socket." );
			var owner = graph.Document.FindNode( node );
			var definition = graph.Document.Describe( owner );
			if ( definition == null || !(input != null ? definition.Inputs : definition.Outputs).Contains( socket ) )
				throw new ArgumentException( $"Node '{node}' has no {(input != null ? "input" : "output")} named '{socket}'." );
			if ( output != null && graph.Document.SourceError( owner, output ) is {} error )
				throw new ArgumentException( error );
			width = definition.PortWidth( socket, output != null );
		}
		nodes = NodeDefinition.Search( nodes, filter );

		var matches = nodes.Select( n =>
		{
			string port = null;
			bool compatible = socket == null || n.TryGetConnectingPort( graph.Document, node, socket, width, input != null, out port );
			return (Definition: n, Port: port, Compatible: compatible);
		} ).Where( hit => hit.Compatible ).ToArray();
		return new
		{
			revision = graph?.Revision,
			operations = matches.Select( hit =>
			{
				var n = hit.Definition;
				return new { n.Name, n.Aliases, n.DisplayName, n.Description, n.Category, n.Inputs, n.Outputs, n.InputDescriptions, n.OutputDescriptions, n.InputWidth, n.ResultWidth, n.InputWidths, n.OutputWidths, n.PixelOnly, n.PixelOutputs, imageType = n.HasImage ? (n.Name switch { "TextureCube" => "Cube", "Texture3D" => "3D", "Texture2DArray" => "2DArray", _ => "2D" }) : null, n.Parameters, n.Toggle, Choice = n.Choices.FirstOrDefault(), n.Choices, output = n.Outputs.FirstOrDefault(), connectingPort = hit.Port };
			} ).ToArray(),
			constants = matches.Where( hit => hit.Definition.ConstantWidth > 0 ).Select( hit => hit.Definition.Name ).ToArray()
		};
	}

	/// <summary>Add a node at the root or inside the specified group ID. Omit both coordinates for automatic placement. Returns its ID for wiring and edits.</summary>
	[McpTool( "shadergraph_add_node" )]
	public static async Task<object> AddNode( string path, string revision, string type, float? x = null, float? y = null, string group = null )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc =>
		{
			var node = CreateNode( doc, type, x, y, group );
			if ( x == null && y == null ) GraphLayout.PlaceNodes( doc, [node] );
			id = node.Id;
			doc.History.NoteInsertion( group, [id] );
		} );
		return new { revision = next, id };
	}

	/// <summary>Add a use of a named parameter from shadergraph_list_parameters. Texture references sample the same image with independent Coords, Filter and address modes.</summary>
	[McpTool( "shadergraph_add_reference" )]
	public static async Task<object> AddReference( string path, string revision, string parameter, float? x = null, float? y = null, string group = null )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc =>
		{
			var node = doc.AddReference( parameter, group, CanvasPosition( x, y ) );
			if ( x == null && y == null ) GraphLayout.PlaceNodes( doc, [node] );
			id = node.Id;
			doc.History.NoteInsertion( group, [id] );
		} );
		return new { revision = next, id };
	}

	/// <summary>Restore a missing root output on an imported graph or function. Returns its ID for wiring.</summary>
	[McpTool( "shadergraph_restore_output" )]
	public static async Task<object> RestoreOutput( string path, string revision )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc => id = doc.RestoreOutput( path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) ) );
		return new { revision = next, id };
	}

	private static Vector2 CanvasPosition( float? x, float? y )
	{
		if ( !float.IsFinite( x ?? 0 ) || !float.IsFinite( y ?? 0 ) )
			throw new ArgumentException( "Node coordinates must be finite." );
		return new( x ?? 0, y ?? 0 );
	}

	private static GraphNode CreateNode( GraphDocument doc, string type, float? x, float? y, string group )
	{
		var definition = string.IsNullOrWhiteSpace( type ) ? null : NodeCatalog.Find( type );
		if ( definition?.CanCreate != true )
			throw new ArgumentException( $"Unknown node type '{type}'." );
		if ( !definition.Supports( doc.Domain ) ) throw new ArgumentException( definition.DomainError );
		var position = CanvasPosition( x, y );
		return doc.AddNode( type, group, position );
	}

	/// <summary>Set a canvas title without changing a parameter name or binding. Omit title to restore automatic naming.</summary>
	[McpTool( "shadergraph_set_title" )]
	public static Task<string> SetTitle( string path, string revision, string node, string title = null ) =>
		EditAsync( path, revision, doc => doc.SetTitle( doc.FindNode( node ), title ), node, "Title" );

	/// <summary>Edit a CommentNode annotation. Omitted fields keep their current values. Size is in canvas coordinates.</summary>
	[McpTool( "shadergraph_set_comment" )]
	public static Task<string> SetComment( string path, string revision, string node, string title = null, string description = null,
		CommentColor? color = null, Vector2? size = null, bool? shrink = null ) =>
		EditAsync( path, revision, doc =>
		{
			var model = doc.FindNode( node );
			var current = model.Comment;
			if ( size.HasValue && (shrink ?? current.Shrink) ) throw new ArgumentException( "Turn off Shrink to set a manual size." );
			if ( color.HasValue && !Enum.IsDefined( color.Value ) ) throw new ArgumentException( "Choose a comment color from the list." );
			if ( size is {} s && (!s.IsFinite || GraphNode.CommentLimits.ClosestPoint( s ) != s) )
				throw new ArgumentException( "Use a comment width and height between 64 and 10000." );
			doc.History.SetComment( model, current with
			{
				Title = title ?? current.Title,
				Description = description ?? current.Description,
				Color = color ?? current.Color,
				Shrink = shrink ?? current.Shrink,
				Size = size ?? current.Size
			} );
		}, node, "Comment" );

	/// <summary>Set the comment shown above a reroute. Use an empty string to clear it.</summary>
	[McpTool( "shadergraph_set_reroute_comment" )]
	public static Task<string> SetRerouteComment( string path, string revision, string node, string comment ) =>
		EditAsync( path, revision, doc => doc.FindNode( node ).SetRerouteComment( doc, comment ), node, "Comment" );

	/// <summary>Remove selected node IDs in one edit. Includes group descendants and disconnects their wires.</summary>
	[McpTool( "shadergraph_remove_nodes" )]
	public static Task<string> RemoveNodes( string path, string revision, string[] nodes ) =>
		EditAsync( path, revision, doc => doc.RemoveSelection( (nodes ?? []).Distinct().ToArray() ) );

	/// <summary>Add a reusable function call at the root or inside the specified group ID. Omit both coordinates for automatic placement. Returns its node ID and sockets.</summary>
	[McpTool( "shadergraph_add_function" )]
	public static async Task<object> AddFunction( string path, string revision, string function, float? x = null, float? y = null, string group = null )
	{
		var reference = await GraphAssets.LoadFunctionAsync( GraphAssets.Resolve( path ), function );
		GraphNode node = null;
		var next = await EditAsync( path, revision, doc =>
		{
			node = doc.AddFunction( reference, CanvasPosition( x, y ), group );
			if ( x == null && y == null ) GraphLayout.PlaceNodes( doc, [node] );
		} );
		return new { revision = next, id = node.Id, reference.Definition.Inputs, reference.Definition.Outputs };
	}

	/// <summary>Extract selected nodes and group contents into a new project .shdrfunc. Replace them with a wired call and return its ID.</summary>
	[McpTool( "shadergraph_extract_function" )]
	public static async Task<object> ExtractFunction( string path, string revision, string[] nodes, string function )
	{
		var absolute = GraphAssets.Resolve( path );
		var page = ShaderGraphWindow.FindOpenGraph( absolute );
		string next = null, id = null;
		await GraphAssets.ExtractFunctionAsync( absolute, page, revision, nodes, function, async apply =>
		{
			next = await EditAsync( absolute, revision, caller => id = apply( caller ) );
		} );
		return new { revision = next, id, function };
	}

	/// <summary>Set a numeric constant. Supply one number per component.</summary>
	[McpTool( "shadergraph_set_value" )]
	public static Task<string> SetValue( string path, string revision, string node, float[] values ) =>
		EditAsync( path, revision, doc => doc.SetConstant( doc.FindNode( node ), values ), node );

	/// <summary>Expose a numeric constant, texture or Branch as a material property or render attribute. Clear the name to restore its default binding.</summary>
	[McpTool( "shadergraph_set_material_parameter" )]
	public static Task<string> SetMaterialParameter( string path, string revision, string node, string name, bool attribute = false ) =>
		EditAsync( path, revision, doc => doc.SetMaterialParameter( doc.FindNode( node ), name, attribute ), node, "Name" );

	/// <summary>Organize a material parameter or texture. Omit a field to preserve it. An empty group or zero priority restores its default.</summary>
	[McpTool( "shadergraph_set_material_group" )]
	public static Task<string> SetMaterialGroup( string path, string revision, string node, string group = null, int? priority = null ) =>
		EditAsync( path, revision, doc => doc.SetMaterialGroup( doc.FindNode( node ), group, priority ), node, "MaterialGroup" );

	/// <summary>Repair unreadable material settings, including group fields and texture flags. Preserves valid fields, node values and wiring.</summary>
	[McpTool( "shadergraph_repair_material_settings" )]
	public static Task<string> RepairMaterialSettings( string path, string revision, string node ) =>
		EditAsync( path, revision, doc => doc.RepairMaterialSettings( doc.FindNode( node ) ), node, "UI" );

	/// <summary>Set the editing increment for a numeric constant or floating-point function input. Zero restores the default increment.</summary>
	[McpTool( "shadergraph_set_parameter_step" )]
	public static Task<string> SetParameterStep( string path, string revision, string node, float step ) =>
		EditAsync( path, revision, doc => doc.SetParameterStep( doc.FindNode( node ), step ), node, "Step" );

	/// <summary>Choose Auto, Slider or Color for a numeric constant. Color requires RGB or RGBA. Slider accepts optional minimum and maximum limits. Use axis X, Y, Z or W to change just that component. Omit axis to apply each supplied limit to every component.</summary>
	[McpTool( "shadergraph_set_parameter_control" )]
	public static Task<string> SetParameterControl( string path, string revision, string node, NumericControl control, float? minimum = null, float? maximum = null, string axis = null ) =>
		EditAsync( path, revision, doc => doc.SetParameterControl( doc.FindNode( node ), control, minimum, maximum, axis ), node, "Control" );

	/// <summary>Set the default of an unconnected scalar function input, such as noise Scale or Detail.</summary>
	[McpTool( "shadergraph_set_input" )]
	public static Task<string> SetInput( string path, string revision, string node, string input, float value ) =>
		EditAsync( path, revision, doc => doc.SetInput( doc.FindNode( node ), input, [value] ), node, input );

	/// <summary>Set an unconnected numeric socket default, supplying one finite number per component.</summary>
	[McpTool( "shadergraph_set_input_components" )]
	public static Task<string> SetInputComponents( string path, string revision, string node, string input, float[] values ) =>
		EditAsync( path, revision, doc => doc.SetInput( doc.FindNode( node ), input, values ), node, input );

	/// <summary>Restore the inherited default of an unconnected numeric socket, including a function call override.</summary>
	[McpTool( "shadergraph_reset_input" )]
	public static Task<string> ResetInput( string path, string revision, string node, string input ) =>
		EditAsync( path, revision, doc =>
		{
			var target = doc.FindNode( node );
			doc.ResetInput( target, doc.EditableInput( target, input ) );
		}, node, input );

	/// <summary>Set a boolean node option listed by node_types, such as Map Range's Clamp.</summary>
	[McpTool( "shadergraph_set_toggle" )]
	public static Task<string> SetToggle( string path, string revision, string node, string name, bool enabled ) =>
		EditAsync( path, revision, doc => doc.SetToggle( doc.FindNode( node ), name, enabled ), node, name );

	/// <summary>Set the precision of a DDX or DDY node to Standard, Coarse or Fine.</summary>
	[McpTool( "shadergraph_set_derivative_precision" )]
	public static Task<string> SetDerivativePrecision( string path, string revision, string node, string precision ) =>
		SetChoice( path, revision, node, "Precision", precision );

	/// <summary>Set an enum option using a choice name and value listed by shadergraph_node_types.</summary>
	[McpTool( "shadergraph_set_choice" )]
	public static Task<string> SetChoice( string path, string revision, string node, string name, string value ) =>
		EditAsync( path, revision, doc => doc.SetChoice( doc.FindNode( node ), name, value ), node, name );

	/// <summary>Set a Color Ramp's gradient. Supply color stops with t and c (RGBA), alpha stops with t and a, and blend Linear or Stepped.</summary>
	[McpTool( "shadergraph_set_color_ramp" )]
	public static Task<string> SetGradient( string path, string revision, string node, GradientSpec gradient ) =>
		SetColorRamp( path, revision, node, gradient?.ToGradient() ?? throw new ArgumentNullException( nameof(gradient) ) );

	public static Task<string> SetColorRamp( string path, string revision, string node, Sandbox.Gradient gradient ) =>
		EditAsync( path, revision, doc => doc.SetRamp( doc.FindNode( node ), gradient ), node, "Gradient" );

	/// <summary>Set the texture's material key. An empty name restores automatic naming.</summary>
	[McpTool( "shadergraph_set_texture_name" )]
	public static Task<string> SetTextureName( string path, string revision, string node, string name ) =>
		EditAsync( path, revision, doc => doc.SetTextureName( doc.FindNode( node ), name ), node, "Name" );

	/// <summary>Set the filename suffix used to match images in the material editor. Clear it to restore the default.</summary>
	[McpTool( "shadergraph_set_texture_suffix" )]
	public static Task<string> SetTextureSuffix( string path, string revision, string node, string suffix ) =>
		EditAsync( path, revision, doc => doc.SetTextureSuffix( doc.FindNode( node ), suffix ), node, "FileSuffix" );

	/// <summary>Set the color sampled when a texture has no image. Accepts a color name, hex RGBA or four comma-separated RGBA floats.</summary>
	[McpTool( "shadergraph_set_texture_default" )]
	public static Task<string> SetTextureDefault( string path, string revision, string node, string color ) =>
		EditAsync( path, revision, doc => doc.SetTextureDefault( doc.FindNode( node ), ParseTextureColor( color ) ), node, "DefaultColor" );

	private static Color ParseTextureColor( string color ) =>
		GraphNumbers.ParseColor( color ) ?? throw new ArgumentException( GraphNode.InvalidTextureColor );

	/// <summary>Choose a mounted image for a texture node, or clear its image path.</summary>
	[McpTool( "shadergraph_set_image" )]
	public static async Task<string> SetImage( string path, string revision, string node, string image )
	{
		var absolute = GraphAssets.Resolve( path );
		var pick = await GraphAssets.LoadImagePick( image );
		// Check the revision and apply the edit together after the texture is ready.
		return await EditAsync( absolute, revision, doc => doc.SetImage( doc.FindNode( node ), pick ), node, "Image" );
	}

	/// <summary>Connect an output to an input, or disconnect by omitting fromNode. Omit output to use the sole socket or Result. To replace a wire, specify its new source directly. A disconnect restores the input default and is rejected if that would overflow Append Vector.</summary>
	[McpTool( "shadergraph_connect" )]
	public static Task<string> Connect( string path, string revision, string toNode, string input, string fromNode = "", string output = null )
		=> EditAsync( path, revision, doc => doc.Connect( toNode, input, fromNode, output ) );

	/// <summary>Insert a reroute on a connected input at canvas coordinates x and y. Use the underlying destination node for a group input. The wire determines the canvas. Returns the new node ID and revision.</summary>
	[McpTool( "shadergraph_insert_reroute" )]
	public static async Task<object> InsertReroute( string path, string revision, string toNode, string input, float x, float y )
	{
		var position = CanvasPosition( x, y );
		string id = null;
		var next = await EditAsync( path, revision, doc => id = doc.InsertReroute( doc.FindNode( toNode ), input, position ).Id );
		return new { revision = next, id };
	}

	/// <summary>Remove a connected reroute and wire all its destinations back to its source.</summary>
	[McpTool( "shadergraph_dissolve_reroute" )]
	public static Task<string> DissolveReroute( string path, string revision, string node ) =>
		EditAsync( path, revision, doc => doc.DissolveReroute( doc.FindNode( node ) ) );

	/// <summary>Adjust one bend of the grid wire attached to a destination input. Omit offset to reset it.
	/// Middle is the horizontal offset from the output clearance (12 graph units beyond the socket).
	/// For a returning wire, Exit goes right from the output clearance, Entry goes left from the input clearance
	/// (negative), and Across is the vertical offset from the output socket (positive down). Read wireBends with shadergraph_inspect_node.</summary>
	[McpTool( "shadergraph_set_wire_bend" )]
	public static Task<string> SetWireBend( string path, string revision, string toNode, string input, WireBend segment, float? offset = null ) =>
		EditAsync( path, revision, doc => doc.FindNode( toNode ).MoveHandle( doc, input, segment, offset ), toNode, GraphNode.WireLayoutField );

	/// <summary>Generate the graph's native Borealis surface and report invalid connections or unsupported nodes.</summary>
	[McpTool.ReadOnly( "shadergraph_generate" )]
	public static Task<string> GenerateAsync( string path )
	{
		var input = new CompilerInput( path );
		return Task.Run( () => Generate( input ) );
	}

	public static string Generate( string path ) => Generate( new CompilerInput( path ) );

	private static string Generate( CompilerInput input ) =>
		new SurfaceCompiler( input.Open() ) { ReadFunction = input.ReadFunction }.Generate( GraphAssets.SurfaceName( Path.ChangeExtension( input.Path, ".shader" ) ) );


	/// <summary>Write a surface graph's final Borealis .shader to project assets. To replace an export, supply its previous returned revision.</summary>
	[McpTool( "shadergraph_export_shader" )]
	public static Task<string> ExportShaderAsync( string path, string destination, string previousRevision = null )
	{
		var input = CaptureExportInput( path );
		return GraphAssets.ExportShaderAsync( destination, previousRevision, () => input.GenerateExport( destination ) );
	}

	public static string ExportShader( string path, string destination, string previousRevision = null ) =>
		GraphAssets.ExportShader( destination, CaptureExportInput( path ).GenerateExport( destination ), previousRevision );

	private static CompilerInput CaptureExportInput( string path )
	{
		var input = new CompilerInput( path );
		if ( input.PendingEdit is {} message ) throw new IOException( message );
		return input;
	}

	/// <summary>Undo the last edit at this revision. Open tabs follow editor undo and may need saving. Closed files update on disk.</summary>
	[McpTool( "shadergraph_undo" )]
	public static Task<string> Undo( string path, string revision ) => ExecuteAsync( path, revision, GraphAssets.Command.Undo );

	/// <summary>Redo the next edit at this revision. Inspect returns the available undo and redo action names.</summary>
	[McpTool( "shadergraph_redo" )]
	public static Task<string> Redo( string path, string revision ) => ExecuteAsync( path, revision, GraphAssets.Command.Redo );

	private static async Task<string> ExecuteAsync( string path, string revision, GraphAssets.Command command, GraphBatch batch = default )
	{
		var absolute = EditPath( path, revision );
		if ( await ShaderGraphWindow.FindEditTarget( absolute ) is not {} page )
			return await GraphAssets.EditFileAsync( absolute, revision, command, batch );
		return command == GraphAssets.Command.Edit
			? await page.ApplyEditAsync( revision, batch )
			: page.ReplayRevision( revision, command == GraphAssets.Command.Redo );
	}

	private static string EditPath( string path, string revision )
	{
		if ( string.IsNullOrEmpty( revision ) ) throw new ArgumentException( "Supply the revision returned by inspect or create." );
		return GraphAssets.Resolve( path );
	}

	private static Task<string> EditAsync( string path, string revision, Action<GraphDocument> change, string valueNode = null, string port = null, IReadOnlyCollection<string> movedNodes = null ) =>
		ExecuteAsync( path, revision, GraphAssets.Command.Edit, new( change, valueNode, port, movedNodes ) );

	// Synchronous entry point for direct C# callers.
	private static string Edit( string path, string revision, Action<GraphDocument> change, IReadOnlyCollection<string> movedNodes = null )
	{
		var absolute = EditPath( path, revision );
		var batch = new GraphBatch( change, MovedNodes: movedNodes );
		return ShaderGraphWindow.FindOpenGraph( absolute ) is {} page
			? page.ApplyEdit( revision, batch )
			: GraphAssets.EditFile( absolute, revision, GraphAssets.Command.Edit, batch );
	}
}
