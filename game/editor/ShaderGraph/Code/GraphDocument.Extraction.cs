using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	private static bool MustStayInCaller( GraphNode node ) =>
		node.ParameterSource != null || node.Kind is "Result" or "FunctionResult" or "SubgraphInput" ||
		(ParameterPrefix( node.Kind ) != null && !string.IsNullOrWhiteSpace( node.ParameterName ));

	internal bool CanExtract( IEnumerable<GraphNode> selection )
	{
		bool hasOutput = false;
		foreach ( var node in WithContents( selection ) )
		{
			if ( MustStayInCaller( node ) ) return false;
			// Opening a menu must not load function assets from disk. Extraction validates their actual returns.
			if ( !hasOutput )
				hasOutput = node.Kind == "SubgraphNode" || NodeCatalog.Find( node.Kind )?.Outputs.Length > 0;
		}
		return hasOutput;
	}

	/// <summary>Build the function independently. Apply its replacement only after its asset is available.</summary>
	internal (GraphDocument Function, Func<GraphDocument, string> Replace) ExtractSelection( string asset, string[] selection )
	{
		if ( selection is not { Length: > 0 } ) throw new ArgumentException( "Select nodes to extract." );
		var roots = selection.Distinct().Select( FindNode ).ToArray();
		var parent = roots[0].GroupId;
		if ( roots.Any( n => n.GroupId != parent ) ) throw new ArgumentException( "Select nodes from one graph level." );
		var selected = WithContents( roots ).ToDictionary( n => n.Id );
		var function = CreateDocument( true, assetDomain );
		function.Options = function.Options with { Shading = ShadingModel, Blend = BlendMode };
		foreach ( var node in selected.Values )
		{
			if ( MustStayInCaller( node ) )
				throw new ArgumentException( "Keep the graph interface in its caller. Select the operations connected to it." );
			var copy = node.Export( copy: true );
			if ( (string)copy["GroupId"] == parent ) copy.Remove( "GroupId" );
			function.Insert( copy );
		}

		var inputs = new Dictionary<string, OutputSocket>();
		var pins = new Dictionary<(string Node, string Port, bool Output), string>();
		var implicitInputs = new Dictionary<OutputSocket, GraphNode>();
		var destinations = new List<(string Node, string Input, string Output)>();
		var inputNames = new HashSet<string>();
		var outputNames = new HashSet<string>();
		var outputs = new List<(string Name, string Type, OutputSocket Source)>();
		var top = roots.Min( n => n.Position.y );
		var left = roots.Min( n => n.Position.x ) - GraphLayout.ColumnSpacing;
		function.MaterialOutput.Position = new( roots.Max( GraphLayout.NextColumn ), top );

		// Start with the visible interface. Its order, names and shared pins are independent
		// of the order in which consumers happen to be stored in the document.
		var groups = roots.Where( n => n.Kind == GroupType ).Concat( ParentGroups( parent ) ).ToArray();
		if ( groups.Length > 0 )
		{
			var boundaries = ProjectGroups( groups );
			foreach ( var group in groups ) ExposePins( boundaries[group.Id] );
		}

		if ( inputs.Count < inputNames.Count ) CheckExtractedDefaults( function, selected.Values );

		foreach ( var (source, port, id, input) in Wires() )
		{
			if ( port == null ) continue;
			bool inside = selected.ContainsKey( id );
			if ( selected.ContainsKey( source ) == inside ) continue;
			if ( !inside )
			{
				destinations.Add( (id, input, ExposeOutput( source, port )) );
				continue;
			}
			var target = function.FindNode( id );
			// A group input may already have connected several children, including nested groups.
			if ( target.Source( input )?.Node != source ) continue;
			var wire = new OutputSocket( source, port );
			if ( !implicitInputs.TryGetValue( wire, out var argument ) )
			{
				argument = AddArgument( wire, null );
				implicitInputs.Add( wire, argument );
			}
			function.SetWire( target, input, new( argument.Id, "Result" ) );
			pins[(id, input, false)] = argument.Declaration.Name;
		}
		if ( outputs.Count == 0 )
		{
			// A disconnected selection still makes a useful function. Expose its terminal nodes' sockets.
			var used = selected.Values.SelectMany( n => n.Inputs.Values ).Select( wire => wire.Node ).ToHashSet();
			foreach ( var (id, node) in selected )
			{
				if ( used.Contains( id ) || Describe( node ) is not {} definition ) continue;
				foreach ( var port in definition.Outputs ) ExposeOutput( id, port );
			}
		}
		if ( outputs.Count == 0 ) throw new InvalidDataException( "Select a node with an output to extract." );
		// A reroute can depend on an input encountered after its consumer.
		foreach ( var (name, type, source) in outputs )
			function.AddFunctionOutput( name, type, source );

		var position = roots[0].Position;
		var reference = new FunctionReference( asset, function.DescribeInterface() );
		return (function, caller =>
		{
			var call = caller.AddFunction( reference, position, parent );
			var id = call.Id;
			caller.Remove( selection.Select( caller.FindNode ) );
			foreach ( var (name, source) in inputs ) caller.Connect( id, name, source.Node, source.Output );
			foreach ( var dest in destinations ) caller.RestoreConnection( dest.Node, dest.Input, id, dest.Output );
			foreach ( var group in caller.ParentGroups( parent ) ) caller.RetargetPins( group, id, pins );
			return id;
		} );

		void ExposePins( GroupBoundary boundary )
		{
			// A connection between selected groups stays private unless it also feeds an external node.
			HashSet<(string, string)> internalOutputs = null;
			if ( roots.Length > 1 )
			{
				internalOutputs = boundary.Outputs.Where( w => selected.ContainsKey( w.Target ) ).Select( w => (w.Source, w.Output) ).ToHashSet();
				foreach ( var w in boundary.Outputs )
					if ( !selected.ContainsKey( w.Target ) ) internalOutputs.Remove( (w.Source, w.Output) );
			}

			var shared = new Dictionary<int, GraphNode>();
			foreach ( var pin in boundary.Ports() )
			{
				if ( !selected.TryGetValue( pin.Node, out var child ) ) continue;
				var label = pin.Name ?? child.GroupPortLabel( Describe( child ), pin.Port, pin.Output );
				if ( pin.Output )
				{
					if ( internalOutputs?.Contains( (pin.Node, pin.Port) ) == true ) continue;
					ExposeOutput( pin.Node, pin.Port, label );
					continue;
				}

				var source = child.Source( pin.Port );
				var target = (pin.Node, pin.Port, false);
				if ( source is {} link && selected.ContainsKey( link.Node ) ) continue;
				if ( pins.ContainsKey( target ) ) continue;
				if ( !shared.TryGetValue( pin.Shared, out var argument ) )
				{
					argument = source is {} wire ? AddArgument( wire, label ) : AddDefault( child, pin.Port, label );
					if ( pin.Shared != 0 ) shared.Add( pin.Shared, argument );
				}
				pins.Add( target, argument.Declaration.Name );
				if ( function.FindNode( pin.Node ).Source( pin.Port )?.Node != argument.Id )
					function.Connect( pin.Node, pin.Port, argument.Id, "Result" );
			}
		}

		GraphNode AddDefault( GraphNode node, string port, string label )
		{
			var input = FindEditableInput( node, port );
			if ( input == null )
				throw GraphCompileException.At( node.Id, port, $"Connect '{label}' before extraction. Its implicit value cannot be stored as a function default." );
			var values = new float[input.Width];
			var kind = ReadFunctionDefault( node, input, values );
			return Parameter( label, input.Width, values, kind );
		}

		GraphNode Parameter( string label, int width, float[] defaults, NumberKind kind, string texture = null )
		{
			var parameter = function.AddFunctionInput( Name( label, inputNames ), width, defaults, kind, texture );
			parameter.Position = new( left, top + (inputNames.Count - 1) * 128 );
			return parameter;
		}

		GraphNode AddArgument( OutputSocket source, string label )
		{
			var (title, width, kind, texture) = Socket( source.Node, source.Output );
			var parameter = Parameter( label ?? title, width, null, kind, texture );
			inputs.Add( parameter.Declaration.Name, source );
			return parameter;
		}

		static string Name( string label, HashSet<string> names )
		{
			label = label.Trim();
			return UniqueName( ReservedPortName( label ) ? label + " Value" : label, names );
		}

		(string Name, int Width, NumberKind Kind, string Texture) Socket( string source, string port )
		{
			var node = FindNode( source );
			if ( ResolveOutput( node, ref port, allowDefault: false, out var definition ) is {} error )
				throw GraphCompileException.At( source, port, error );
			var label = node.GroupPortLabel( definition, port, true );
			// A function argument or return can't supply the consumer's default texture.
			var texture = ConnectedTextureKind( node, port, out var empty );
			if ( empty != null && InputTextureKind( empty, "Input" ) != null )
				throw GraphCompileException.At( empty.Id, "Input", "Connect a texture to the reroute before extraction." );
			var width = texture == null ? FunctionPortWidth( source, port, definition ) : 0;
			return (string.IsNullOrWhiteSpace( label ) ? port : label, width, definition.PortKind( port, true ), texture);
		}

		string ExposeOutput( string source, string port, string label = null )
		{
			if ( pins.TryGetValue( (source, port, true), out var existing ) ) return existing;
			var (title, width, kind, texture) = Socket( source, port );
			var name = Name( label ?? title, outputNames );
			outputs.Add( (name, FunctionGraph.TextureType( texture ) ?? OutputType( width, kind ), new( source, port )) );
			pins.Add( (source, port, true), name );
			return name;
		}
	}

	private IEnumerable<GraphNode> ParentGroups( string id )
	{
		while ( id != null )
		{
			var group = FindGroup( id );
			yield return group;
			id = group.GroupId;
		}
	}

	// The replacement call takes the place of each extracted endpoint on its enclosing groups.
	// Multiple branches of one shared input can now terminate at the same function argument.
	private void RetargetPins( GraphNode group, string call, Dictionary<(string Node, string Port, bool Output), string> pins )
	{
		var ports = group.DeclaredPorts.Select( pin =>
			pins.TryGetValue( (pin.Node, pin.Port, pin.Output), out var name ) ? pin with { Node = call, Port = name } : pin
		).DistinctBy( p => (p.Node, p.Port, p.Output) ).ToArray();

		// A shared input that collapsed to one endpoint now behaves like an ordinary pin.
		if ( ports.Length < group.DeclaredPorts.Count )
		{
			var counts = ports.Where( p => p.Shared != 0 ).CountBy( p => p.Shared ).ToDictionary();
			for ( int i = 0; i < ports.Length; i++ )
				if ( ports[i].Shared != 0 && counts[ports[i].Shared] == 1 )
					ports[i] = ports[i] with { Shared = 0 };
		}
		group.SetGroupPorts( this, ports );
	}

	private NumberKind ReadFunctionDefault( GraphNode node, ShaderInput input, Span<float> values )
	{
		node.ReadValues( input, values );
		var kind = Describe( node ).PortKind( input.Name, false );
		kind.ConvertDefault( values );
		return kind;
	}

	// An unplugged group input can have a different fallback at each destination.
	// Check the actual fan-out, including branches hidden inside nested groups.
	private void CheckExtractedDefaults( GraphDocument function, IEnumerable<GraphNode> selected )
	{
		Span<float> values = stackalloc float[4];
		foreach ( var original in selected )
		{
			foreach ( var (port, wire) in function.FindNode( original.Id ).Inputs )
			{
				if ( original.Source( port ) != null ) continue;
				var argument = function.FindNode( wire.Node ).FunctionArgument();
				var input = FindEditableInput( original, port );
				if ( input?.Width == argument.Width )
				{
					ReadFunctionDefault( original, input, values[..input.Width] );
					if ( argument.MatchesDefault( values[..input.Width] ) ) continue;
				}
				throw GraphCompileException.At( original.Id, port, $"Connect '{argument.Label}' before extraction. Its destinations have different defaults." );
			}
		}
	}
}
