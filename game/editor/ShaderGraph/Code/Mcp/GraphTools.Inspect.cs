using Editor.Graphs;
using Editor.Mcp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>List named material parameters, render attributes and function inputs in this graph, including unconnected nodes and nodes inside groups.
	/// Each entry identifies its node, display name, binding key, material group and priority. Use shadergraph_inspect_nodes with the returned node IDs for values and limits.</summary>
	[McpTool.ReadOnly( "shadergraph_list_parameters" )]
	public static Task<object> ListParameters( string path ) =>
		InspectAsync<object>( path, graph =>
		{
			var (doc, revision, unsaved, pendingEdit) = graph;
			return new { revision, unsaved, pendingEdit, parameters = doc.NamedParameters() };
		}, placeNodes: false );

	/// <summary>Inspect a node and its sockets, including socket descriptions when available. Width is the declared component count (zero follows the wire).
	/// Outputs include resolvedWidth for the current wiring (zero if unresolved). RGB parameters accept red, green and blue in component order, including HDR values.
	/// Parameters marked IsIndex require non-negative integers. Signed integer sockets accept whole numbers.
	/// Numeric constants include their width, components, control and step. Sliders report per-axis ranges and shared minimum and maximum limits when available. If a stored value is invalid, diagnostic explains the error and shadergraph_set_value can repair it.
	/// Color Ramp nodes include the effective gradient, including the default on a new node.
	/// Material parameters report the editable name and render attribute mode alongside the material group and priority.
	/// Connected inputs report saved wireBends when present. Null offsets use automatic routing. Edit one with shadergraph_set_wire_bend.
	/// Consumers identify downstream node IDs and input names, including wires saved on unavailable node types.
	/// For broken inputs, replacementOutputs lists compatible output names on the existing source. Use shadergraph_connect to replace the wire or omit fromNode to disconnect it. Group pins identify the child socket to edit.</summary>
	[McpTool.ReadOnly( "shadergraph_inspect_node" )]
	public static Task<object> InspectNodeAsync( string path, string node ) =>
		InspectAsync( path, graph => DescribeNode( graph, node ) );

	public static object InspectNode( string path, string node ) => DescribeNode( Read( path ), node );

	/// <summary>Inspect several node IDs in request order from one graph revision. Each result has the same fields as shadergraph_inspect_node.</summary>
	[McpTool.ReadOnly( "shadergraph_inspect_nodes" )]
	public static Task<object[]> InspectNodesAsync( string path, string[] nodes )
	{
		ArgumentNullException.ThrowIfNull( nodes );
		return InspectAsync( path, graph => DescribeNodes( graph, nodes ) );
	}

	public static object[] InspectNodes( string path, string[] nodes )
	{
		ArgumentNullException.ThrowIfNull( nodes );
		return DescribeNodes( Read( path ), nodes );
	}

	private static object[] DescribeNodes( GraphRead graph, string[] nodes )
	{
		if ( nodes.Length == 0 ) return [];
		var sources = nodes.ToHashSet();
		var groups = graph.Document.ProjectGroups( sources.Select( graph.Document.FindNode ) );
		// Groups expose their children's pins and never own a wire themselves.
		var uses = groups.Count == sources.Count ? null :
			graph.Document.OutputWires().Where( wire => sources.Contains( wire.Source ) ).ToLookup( wire => wire.Source );
		return nodes.Select( id => DescribeNode( graph, id, uses?[id], groups.GetValueOrDefault( id ) ) ).ToArray();
	}

	private static object DescribeNode( GraphRead graph, string node, IEnumerable<GraphDocument.GraphWire> uses = null,
		GraphDocument.GroupBoundary boundary = null )
	{
		var (doc, revision, unsaved, pendingEdit) = graph;
		var model = doc.FindNode( node );
		var kind = model.RequireKind();
		if ( kind == GraphDocument.GroupType )
		{
			boundary ??= doc.Boundary( node );
			return new { revision, unsaved, pendingEdit, node, kind, inputs = boundary.Inputs, outputs = boundary.Outputs,
				inputPins = boundary.InputPins.ToArray(), outputPins = graph.OutputPins( boundary ) };
		}

		var data = model.Export();
		var definition = doc.Describe( model, out var error );
		var hasBends = model.HasWireBends;
		var inputs = (definition?.Inputs ?? model.SavedInputs()).Select( name =>
		{
			var diagnostic = doc.BrokenSource( model, name );
			var connected = model.Source( name ).HasValue;
			return new
			{
				name, label = definition?.PortLabel( name, false ) ?? name, description = definition?.PortDescription( name, false ),
				textureKind = definition?.Parameter( name )?.TextureKind,
				boolean = definition?.IsBoolean( name, false ) == true, integer = definition?.PortKind( name, false ) == NumberKind.Int, width = definition?.PortWidth( name, false ) ?? 0, source = connected ? data[name] : null,
				wireBends = connected && hasBends ? new
				{
					Middle = model.HandleOffset( name, WireBend.Middle ),
					Exit = model.HandleOffset( name, WireBend.Exit ),
					Across = model.HandleOffset( name, WireBend.Across ),
					Entry = model.HandleOffset( name, WireBend.Entry )
				} : null,
				diagnostic, replacementOutputs = diagnostic == null ? null : doc.ReplacementOutputs( model, name ).Select( p => p.Port ).ToArray()
			};
		} ).ToArray();
		uses ??= doc.OutputWires( node );
		var consumers = uses.ToLookup( wire => wire.Output );
		var outputs = (definition?.Outputs ?? consumers.Select( port => port.Key ).ToArray()).Select( name =>
		{
			var width = definition?.PortWidth( name, true ) ?? 0;
			return new { name, label = definition?.PortLabel( name, true ) ?? name, description = definition?.PortDescription( name, true ), width,
				textureKind = doc.SourceTextureKind( model, name ), boolean = definition?.IsBoolean( name, true ) == true, integer = definition?.PortKind( name, true ) == NumberKind.Int, resolvedWidth = definition == null ? 0 : graph.Document.ConnectionWidth( node, name, width ),
				consumers = consumers[name].Select( wire => new { node = wire.Target, input = wire.Input } ).ToArray() };
		} ).ToArray();
		if ( definition == null )
			return new { revision, unsaved, pendingEdit, node, kind, data, inputs, outputs, diagnostic = error ?? $"No socket definition is available for {kind}." };

		var overrideError = kind == "SubgraphNode" ? model.OverrideError : null;
		var parameters = definition.Parameters?.Where( p => p.IsEditable ).Select( p =>
		{
			float[] value = null;
			string diagnostic = overrideError;
			bool hasOverride = false;
			if ( diagnostic == null )
			{
				hasOverride = model.HasOverride( p );
				try
				{
					value = new float[p.Width];
					model.ReadValues( p, value );
				}
				catch ( GraphCompileException e ) { value = null; diagnostic = e.Message; }
			}
			return new { p.Name, p.Label, p.Width, p.IsRgb, p.IsIndex, p.IsInteger, p.DragStep, value, editable = overrideError == null && !model.Source( p.Name ).HasValue,
				hasOverride, required = p.IsRequired, diagnostic };
		} ).ToArray();
		var choices = definition.Choices.Where( option => doc.CanEditChoice( model, option ) ).Select( choice =>
		{
			var selected = model.SelectedIndex( choice );
			return new { choice.Name, choice.Options, value = selected >= 0 ? choice.Options[selected] : null };
		} ).ToArray();
		var texture = definition.HasImage ? new
		{
			image = model.ImagePath ?? "",
			textureName = GraphDocument.TextureKey( model.TextureName ),
			textureSuffix = model.TextureSuffix,
			defaultColor = !model.HasInvalidUi ? model.TextureDefault?.Hex : null
		} : null;
		var diagnostic = overrideError;
		var width = definition.ConstantWidth;
		float[] components = null;
		if ( width > 0 )
		{
			try { components = model.Constant( width ).ToArray(); }
			catch ( GraphCompileException e ) { diagnostic = e.Message; }
		}
		bool slider = width > 0 && model.ControlType == NumericControl.Slider;
		var range = slider ? model.SliderRange( width ) : null;
		var ranges = slider ? Enumerable.Range( 0, width ).Select( i =>
		{
			var bounds = model.SliderRange( width, i );
			if ( bounds == null ) diagnostic ??= $"Invalid {"XYZW"[i]} slider limits. Supply both minimum and maximum to repair the range.";
			return new { axis = "XYZW"[i].ToString(), minimum = bounds?.x, maximum = bounds?.y };
		} ).ToArray() : null;
		var constant = width > 0 ? new
		{
			width, value = components, integer = model.IsIntegerConstant, step = model.ParameterStep,
			control = model.ControlType.ToString(), minimum = range?.x, maximum = range?.y, ranges
		} : null;
		object gradient = null;
		if ( kind == "ColorRamp" )
		{
			try
			{
				// The default Color converter rounds small HDR channels to zero.
				var ramp = model.Gradient;
				gradient = new
				{
					blend = ramp.Blending.ToString(),
					color = ramp.Colors?.Select( stop => new { t = stop.Time, c = GraphNumbers.FormatColor( stop.Value ) } ),
					alpha = ramp.Alphas
				};
			}
			catch ( GraphCompileException e ) { diagnostic ??= e.Message; }
		}
		var material = model.SupportsMaterialSettings
			? new
			{
				name = definition.HasImage ? model.TextureName : model.ParameterName,
				attribute = doc.Domain == NodeDomain.PostProcess || (definition.HasImage ? model.TextureAttribute : model.UsesRenderAttribute),
				group = model.ParameterGroup,
				priority = model.ParameterOrder
			} : null;
		if ( material != null ) diagnostic ??= model.MaterialSettingsError;
		if ( texture is { defaultColor: null } ) diagnostic ??= GraphNode.InvalidTextureColor;
		return new { revision, unsaved, pendingEdit, node, kind, slang = kind == "CustomSlang" ? model.Slang : null, model.ParameterSource, muted = model.Bypass.Length > 0, bypassInput = model.Bypass, data, inputs, outputs, parameters, texture, constant, material, gradient, diagnostic,
			unusedWires = model.UnknownInputWires( definition ).ToArray(),
			choice = choices.FirstOrDefault(), choices,
			toggle = definition.Toggle is {} toggle ? new { toggle.Name, toggle.Default, value = model.Selected( toggle ) } : null };
	}
}
