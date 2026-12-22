using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	private HashSet<GraphNode> appends;
	private WidthConstraints constraints;

	private WidthConstraints Widths
	{
		get
		{
			var analysis = constraints ??= new();
			if ( analysis.Dirty ) analysis.Prepare( this );
			return analysis;
		}
	}

	// Prime dynamic outputs on the file loader. After an edit, resolve only the paths we need.
	private void PrepareWidths()
	{
		var analysis = Widths;
		foreach ( var node in nodes )
		{
			if ( node.Kind == null || NodeCatalog.Find( node.Kind ) is not {} type || type.WidthInputs.IsEmpty ) continue;
			analysis.Resolve( this, node.Id, type.Outputs[0] );
		}
	}

	internal int ConnectionWidth( string id, string port, int declared ) =>
		declared != 0 || port == null ? declared : Widths.Resolve( this, id, port );

	internal int WidthLimit( GraphNode target, string input ) =>
		appends is { Count: > 0 } ? Widths.Limit( target, input ) : 4;

	// Only malformed graphs need this table. A new analysis leaves the previous one intact
	// so a multi-call replacement can compare the final widths in one pass.
	private Dictionary<GraphNode, int> AppendOverflows => appends is { Count: > 0 } ? Widths.Overflows : null;

	private void CheckAppendWidths( Dictionary<GraphNode, int> before, string action )
	{
		if ( AppendOverflows is not {} after ) return;
		foreach ( var (node, width) in after )
			if ( width > (before?.GetValueOrDefault( node ) ?? 0) )
				throw GraphCompileException.At( node.Id, "Output",
					$"{action} cancelled. Append Vector would have {width} components. Use Split Vector to keep at most four." );
	}

	internal int AppendOverflow( GraphNode node ) =>
		node.Kind == ChannelNodes.Append.Name ? AppendOverflows?.GetValueOrDefault( node ) ?? 0 : 0;

	// Check the final wiring, never a temporary detach during a drag or a batch edit.
	internal GraphDiagnostic DisconnectionError()
	{
		if ( appends is not { Count: > 0 } || !History.AnyDisconnection( CanWiden ) ) return null;
		return Widths.CheckDefaults( History );

		// Most inputs restore a scalar or feed a fixed-width result. Neither can overflow an Append.
		static bool CanWiden( GraphNode node, string port ) =>
			node.Kind != null && NodeCatalog.Find( node.Kind ) is {} type && type.WidthInputs.Contains( port ) &&
			type.Parameter( port )?.Width != 1;
	}

	// Infer each dynamic output once per wiring change. For paths feeding Append Vector,
	// retain the operands in dependency order to test hypothetical wires without walking again.
	private sealed class WidthConstraints
	{
		private readonly record struct Input( GraphNode Node, string Port, int Source, int Destination, bool Append )
		{
			public Vector4 Apply( Vector4[] widths, Vector4 value )
			{
				ref var width = ref widths[Destination];
				width = Append ? width + value : Vector4.Max( width, value );
				return width;
			}
		}

		private readonly List<Input> inputs = new();
		private readonly Dictionary<(GraphNode, string), int> limits = new();
		// Dynamic nodes have a single output. Width zero means an unresolved wire or a cycle.
		private readonly record struct Result( string Port, int Slot, int Width );
		private readonly Dictionary<string, Result> results = new();
		private readonly Stack<(GraphNode Node, NodeDefinition Type, bool Visited)> pending = new();
		// Slots 1..4 hold fixed widths. Each dynamic node owns one slot after those.
		private const int FirstDynamic = 5;
		private Vector4[] widths = [];
		public Dictionary<GraphNode, int> Overflows { get; private set; }
		public bool Dirty { get; set; } = true;

		public void Prepare( GraphDocument graph )
		{
			Overflows = null;
			limits.Clear();
			results.Clear();
			inputs.Clear();
			pending.Clear();
			if ( graph.appends is { Count: > 0 } )
			{
				foreach ( var append in graph.appends ) pending.Push( (append, ChannelNodes.Append, false) );
				Walk( graph, trackInputs: true );
				if ( widths.Length < FirstDynamic + results.Count ) widths = new Vector4[FirstDynamic + results.Count];
				for ( int i = 1; i < FirstDynamic; i++ ) widths[i] = i;
			}
			Dirty = false;
		}

		public int Resolve( GraphDocument graph, string id, string port )
		{
			if ( !results.TryGetValue( id, out var result ) )
			{
				if ( graph.FindNodeOrDefault( id ) is not { Kind: not null } node || graph.Describe( node ) is not {} type ) return 0;
				if ( type.WidthInputs.IsEmpty ) return FixedWidth( type, port );
				pending.Push( (node, type, false) );
				Walk( graph, trackInputs: false );
				result = results[id];
			}
			return result.Port == port ? result.Width : 0;
		}

		private static int FixedWidth( NodeDefinition type, string port ) =>
			type != null && Array.IndexOf( type.Outputs, port ) >= 0 ? type.PortWidth( port, true ) : 0;

		// Only paths into Append need a slot for testing hypothetical connections.
		private void Walk( GraphDocument graph, bool trackInputs )
		{
			while ( pending.TryPop( out var item ) )
			{
				var (node, type, visited) = item;
				if ( !visited )
				{
					// Mark before descending so even damaged imports with cycles terminate.
					var slot = trackInputs ? FirstDynamic + results.Count : 0;
					if ( !results.TryAdd( node.Id, new( type.Outputs[0], slot, 0 ) ) ) continue;
					pending.Push( (node, type, true) );
					foreach ( var port in type.WidthInputs )
					{
						if ( node.Source( port ) is not {} wire || results.ContainsKey( wire.Node ) ) continue;
						if ( graph.FindNodeOrDefault( wire.Node ) is not { Kind: not null } from ) continue;
						if ( graph.Describe( from ) is {} origin && !origin.WidthInputs.IsEmpty )
							pending.Push( (from, origin, false) );
					}
					continue;
				}

				var result = results[node.Id];
				bool append = type.WidthRule == WidthRule.Append;
				int width = 0;
				bool resolved = true;
				foreach ( var port in type.WidthInputs )
				{
					var (operand, source) = Operand( graph, node, type, port );
					if ( trackInputs ) inputs.Add( new( node, port, Math.Max( 1, source ), result.Slot, append ) );
					resolved &= operand > 0;
					width = append ? width + operand : Math.Max( width, operand );
				}
				if ( append && resolved && width > 4 ) (Overflows ??= new())[node] = width;
				results[node.Id] = result with { Width = resolved && width <= 4 ? width : 0 };
			}
		}

		// Fixed operands use their width as a slot. Dynamic operands also have a separate
		// slot so a change can propagate through several uses of the same output.
		private (int Width, int Slot) Operand( GraphDocument graph, GraphNode node, NodeDefinition type, string port )
		{
			if ( node.Source( port ) is not {} wire )
			{
				var width = DefaultWidth( node, type, port );
				return (width, width);
			}
			if ( results.TryGetValue( wire.Node, out var upstream ) )
				return wire.Output == upstream.Port ? (upstream.Width, upstream.Slot) : default;

			var from = graph.FindNodeOrDefault( wire.Node );
			var declared = from?.Kind == null ? 0 : FixedWidth( graph.Describe( from ), wire.Output );
			return (declared, declared);
		}

		private int DefaultWidth( GraphNode node, NodeDefinition type, string port )
		{
			if ( type.Parameter( port ) is {} parameter ) return parameter.Width;
			Span<float> components = stackalloc float[4];
			try { return Math.Max( 1, node.ReadInputDefault( port, components ) ); }
			catch ( GraphCompileException )
			{
				// A wire can replace a corrupt imported default. Leave that socket available for repair.
				if ( type.WidthRule == WidthRule.Append ) limits[(node, port == "A" ? "B" : "A")] = 0;
				return 0;
			}
		}

		// Unplugging can restore a wider default. Compare the narrowest possible wires (x) with
		// the restored defaults (y) in one pass, even when deleting a whole group of sources.
		public GraphDiagnostic CheckDefaults( GraphHistory history )
		{
			widths.AsSpan( FirstDynamic ).Clear();
			foreach ( ref readonly var edge in CollectionsMarshal.AsSpan( inputs ) )
			{
				var value = widths[edge.Source];
				if ( edge.Source is > 1 and < FirstDynamic && history.WasDisconnected( edge.Node, edge.Port ) )
					value.x = 1;
				var width = edge.Apply( widths, value );
				if ( edge.Append && width.x <= 4 && width.y > 4 )
					return new( "Warning", $"Edit cancelled. The restored default would give Append Vector {width.y} components. Use Split Vector to keep at most four.", edge.Node.Id );
			}
			return null;
		}

		// Compare the current and proposed widths together. A function input can
		// feed both operands, directly or through several different expressions.
		public void CheckResize( string node, int current, int proposed )
		{
			widths.AsSpan( FirstDynamic ).Clear();
			foreach ( ref readonly var edge in CollectionsMarshal.AsSpan( inputs ) )
			{
				var value = widths[edge.Source];
				if ( edge.Source < FirstDynamic && edge.Node.Source( edge.Port ) is { Output: "Result" } wire && wire.Node == node )
					value = new( current, proposed, 0, 0 );
				var width = edge.Apply( widths, value );
				if ( edge.Append && width.y > 4 && width.y > width.x )
					throw GraphCompileException.At( edge.Node.Id, "Output",
						$"Type change cancelled. Append Vector would have {width.y} components. Use Split Vector to keep at most four." );
			}
		}

		// Try scalar, float2, float3 and float4 together. This also handles one value feeding both sides.
		public int Limit( GraphNode target, string input )
		{
			if ( !results.TryGetValue( target.Id, out var result ) || result.Slot == 0 ) return 4;
			var slot = result.Slot;
			if ( limits.TryGetValue( (target, input), out var limit ) ) return limit;
			limit = 4;
			widths.AsSpan( FirstDynamic ).Clear();
			foreach ( ref readonly var edge in CollectionsMarshal.AsSpan( inputs ) )
			{
				var value = edge.Destination == slot && edge.Port == input ? new Vector4( 1, 2, 3, 4 ) : widths[edge.Source];
				var width = edge.Apply( widths, value );
				if ( !edge.Append || width.x == width.w ) continue;
				// Ignore an existing error that no choice at this upstream socket can repair.
				if ( width.x > 4 && edge.Destination != slot ) continue;
				while ( limit > 0 && width[limit - 1] > 4 ) limit--;
			}
			return limits[(target, input)] = limit;
		}
	}
}
